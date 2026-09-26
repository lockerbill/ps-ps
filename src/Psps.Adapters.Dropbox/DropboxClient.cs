using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Auth;
using Psps.Core.Time;

namespace Psps.Adapters.Dropbox;

/// <summary>One Dropbox account's authenticated API client (DS §7.5): an <see cref="HttpClient"/> and a
/// <see cref="RefreshTokenSource"/>, the two API hosts, and the builders for Dropbox's two request styles.
///
/// <para>No <c>Dropbox.Api</c> SDK — the same ruling as OneDrive's (DS §7.4): about a dozen endpoints,
/// forward-only upload bodies whose retry policy the adapter must own, and no new package.</para>
///
/// <para><b>Two request styles.</b> An RPC call (<see cref="Rpc"/>) is <c>POST https://api.dropboxapi.com/2/…</c>
/// with its JSON argument as the body. A content call (<see cref="Content"/>) is
/// <c>POST https://content.dropboxapi.com/2/…</c> whose body is the file's bytes (or nothing, for a
/// download), so its JSON argument travels in the <c>Dropbox-API-Arg</c> HEADER instead — built by
/// <see cref="ArgHeader"/>, which escapes everything outside printable ASCII as <c>\uXXXX</c>, because a
/// header cannot carry raw UTF-8 and Dropbox refuses one that tries.</para>
///
/// <para><b>The 401 replay.</b> Dropbox can refuse a token this process still considers valid (revoked,
/// expired early). <see cref="SendAsync"/> answers that once: it invalidates the cached access token and
/// replays with a fresh one. Only for a <paramref name="replayable"/> request — an RPC call, whose JSON body
/// is rebuilt by the factory, or a download, which has no body. Never for an upload: that request carries
/// the caller's forward-only stream, which the first attempt has already spent.</para></summary>
internal sealed class DropboxClient : IDisposable
{
    public const string RpcBase = "https://api.dropboxapi.com/2/";
    public const string ContentBase = "https://content.dropboxapi.com/2/";

    /// <summary>The header a content call carries its JSON argument in.</summary>
    public const string ArgHeaderName = "Dropbox-API-Arg";

    /// <summary>Relaxed escaping leaves every non-ASCII character raw, so that <see cref="ArgHeader"/> can
    /// escape all of them itself with one rule, rather than depend on which characters a given encoder
    /// happens to consider "safe".</summary>
    private static readonly JsonSerializerOptions ArgOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly RefreshTokenSource _tokens;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _completeAttemptTimeout;
    private bool _disposed;

    /// <param name="attemptTimeout">What bounds one attempt (see <see cref="SendAsync"/>); defaults to
    /// <see cref="DropboxResilienceOptions.DefaultAttemptTimeout"/>.</param>
    /// <param name="completeAttemptTimeout">What bounds one attempt at an upload session's finish (see
    /// <see cref="SendCompletionAsync"/>); defaults to
    /// <see cref="DropboxResilienceOptions.DefaultCompleteAttemptTimeout"/>.</param>
    /// <param name="onRotatedRefreshToken">Handed a rotated refresh token (DS §9.1, ADR-0026); the factory
    /// wires it to <c>PartitionConfig.PersistSecret("refreshToken", …)</c> so the stored config keeps up.</param>
    public DropboxClient(
        DropboxConfig config,
        HttpClient http,
        IClock clock,
        TimeSpan? attemptTimeout = null,
        TimeSpan? completeAttemptTimeout = null,
        Func<string, CancellationToken, Task>? onRotatedRefreshToken = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(clock);

        _http = http;
        _attemptTimeout = attemptTimeout ?? DropboxResilienceOptions.DefaultAttemptTimeout;
        _completeAttemptTimeout = completeAttemptTimeout ?? DropboxResilienceOptions.DefaultCompleteAttemptTimeout;
        _tokens = new RefreshTokenSource(
            http,
            DropboxConfig.TokenEndpoint,
            config.AppKey,
            config.AppSecret,
            config.RefreshToken,
            extraParameters: null,
            DropboxErrors.Map,
            clock,
            onRotatedRefreshToken);
    }

    public static Uri Rpc(string endpoint)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpoint);
        return new Uri(RpcBase + endpoint);
    }

    public static Uri Content(string endpoint)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpoint);
        return new Uri(ContentBase + endpoint);
    }

    /// <summary>An RPC request: the argument as a JSON body. A null argument is sent as the JSON literal
    /// <c>null</c>, which is how Dropbox's own SDKs call an endpoint that takes none
    /// (<c>users/get_space_usage</c>).</summary>
    public static HttpRequestMessage RpcRequest(string endpoint, JsonObject? argument) =>
        new(HttpMethod.Post, Rpc(endpoint))
        {
            Content = new StringContent(argument?.ToJsonString() ?? "null", Encoding.UTF8, "application/json"),
        };

    /// <summary>A content request with no body — a download. The argument rides in
    /// <see cref="ArgHeaderName"/>, and there is deliberately no <c>Content-Type</c>: Dropbox refuses one on
    /// a download endpoint.</summary>
    public static HttpRequestMessage ContentRequest(string endpoint, JsonObject argument)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Content(endpoint));
        request.Headers.TryAddWithoutValidation(ArgHeaderName, ArgHeader(argument));
        return request;
    }

    /// <summary>A content request whose body is the caller's stream — an upload. The length is declared out
    /// of band because the body is not seekable; without it the request would go out chunked.</summary>
    public static HttpRequestMessage UploadRequest(string endpoint, JsonObject argument, Stream body, long length)
    {
        var request = ContentRequest(endpoint, argument);
        var content = new StreamContent(body);
        content.Headers.ContentLength = length;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content = content;
        return request;
    }

    /// <summary>The <c>Dropbox-API-Arg</c> value: the argument as JSON with every character outside
    /// printable ASCII (<c>0x20</c>–<c>0x7E</c>) written as <c>\uXXXX</c>. Still valid JSON — a surrogate
    /// pair becomes two escapes, which is how JSON spells a character beyond the BMP — so it parses back to
    /// exactly the path that was meant.</summary>
    public static string ArgHeader(JsonObject argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        var json = argument.ToJsonString(ArgOptions);
        var builder = new StringBuilder(json.Length + 16);

        foreach (var c in json)
        {
            if (c is >= ' ' and < '\u007f')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    /// <summary>Sends an authenticated request. <paramref name="build"/> is a factory rather than a message
    /// because a <see cref="HttpRequestMessage"/> cannot be sent twice and this may send two: a <c>401</c>
    /// on a <paramref name="replayable"/> request invalidates the cached access token and tries once more.
    ///
    /// <para><b>The attempt timeout.</b> The named client has no <c>HttpClient.Timeout</c> (it would cut off a
    /// slow upload's body), so each attempt is bounded here instead: the token fetch always, and — for a
    /// <paramref name="replayable"/> request, which carries no caller body — the send up to the response
    /// (its headers, for <see cref="HttpCompletionOption.ResponseHeadersRead"/>; the whole buffered body
    /// otherwise). The timer is gone once the response is handed back, so a download's stream is never tied
    /// to it; an upload's body send is bounded only by the caller's token. When the timer fires first the
    /// <see cref="OperationCanceledException"/> reaches the pipeline with the caller's token NOT cancelled,
    /// which maps to a retryable <c>StorageUnavailableException</c> that the breaker counts.</para>
    ///
    /// <para>The caller owns the returned response and must dispose it.</para></summary>
    public Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build,
        bool replayable,
        HttpCompletionOption completion,
        CancellationToken ct) =>
        SendCoreAsync(build, replayable, completion, _attemptTimeout, ct);

    /// <summary>The request that COMPLETES an upload session (<c>upload_session/finish</c>): replayable, but
    /// under the longer <see cref="DropboxResilienceOptions.CompleteAttemptTimeout"/>, because Dropbox
    /// assembles the whole object before it answers — minutes, for a multi-gigabyte session — and a finish
    /// cut off early is retried into a session Dropbox has already closed.</summary>
    public Task<HttpResponseMessage> SendCompletionAsync(
        Func<HttpRequestMessage> build,
        HttpCompletionOption completion,
        CancellationToken ct) =>
        SendCoreAsync(build, replayable: true, completion, _completeAttemptTimeout, ct);

    private async Task<HttpResponseMessage> SendCoreAsync(
        Func<HttpRequestMessage> build,
        bool replayable,
        HttpCompletionOption completion,
        TimeSpan attemptTimeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var response = await SendOnceAsync(build, bounded: replayable, completion, attemptTimeout, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !replayable)
        {
            return response;
        }

        // A second 401 is a real credential problem, and a loop would spend the refresh token on it.
        response.Dispose();
        _tokens.Invalidate();
        return await SendOnceAsync(build, bounded: replayable, completion, attemptTimeout, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tokens.Dispose();
        _http.Dispose();
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<HttpRequestMessage> build,
        bool bounded,
        HttpCompletionOption completion,
        TimeSpan attemptTimeout,
        CancellationToken ct)
    {
        // Disposed when this returns: the timer stops, and nothing handed back is tied to it.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(attemptTimeout);

        var token = await _tokens.GetAccessTokenAsync(attempt.Token).ConfigureAwait(false);

        using var request = build();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request, completion, bounded ? attempt.Token : ct).ConfigureAwait(false);
    }
}
