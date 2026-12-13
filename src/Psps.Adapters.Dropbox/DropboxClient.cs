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
    private readonly TimeProvider _time;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _completeAttemptTimeout;
    private readonly TimeSpan _responseWaitTimeout;
    private bool _disposed;

    /// <param name="timeProvider">What the attempt timeout, the response-wait timer and a <c>Retry-After</c>
    /// HTTP-date are measured against; defaults to <see cref="TimeProvider.System"/>. A caller that also
    /// builds a <see cref="DropboxPipeline"/> or the owning adapter should hand all three the SAME instance,
    /// or a fake clock in a test would move only part of the machinery.</param>
    /// <param name="attemptTimeout">What bounds one attempt (see <see cref="SendAsync"/>); defaults to
    /// <see cref="DropboxResilienceOptions.DefaultAttemptTimeout"/>.</param>
    /// <param name="completeAttemptTimeout">What bounds the wait for a RESPONSE, once the finish request's
    /// (empty) body has gone out, at an upload session's finish (see <see cref="SendCompletionAsync"/>);
    /// defaults to <see cref="DropboxResilienceOptions.DefaultCompleteAttemptTimeout"/>.</param>
    /// <param name="responseWaitTimeout">What bounds the wait for a RESPONSE once a caller's body — a
    /// <c>files/upload</c>, an <c>upload_session/append_v2</c> — has gone out completely (DS §7.5); defaults
    /// to <see cref="DropboxResilienceOptions.DefaultResponseWaitTimeout"/>.</param>
    /// <param name="onRotatedRefreshToken">Handed a rotated refresh token (DS §9.1, ADR-0026); the factory
    /// wires it to <c>PartitionConfig.PersistSecret("refreshToken", …)</c> so the stored config keeps up.</param>
    public DropboxClient(
        DropboxConfig config,
        HttpClient http,
        IClock clock,
        TimeSpan? attemptTimeout = null,
        TimeSpan? completeAttemptTimeout = null,
        Func<string, CancellationToken, Task>? onRotatedRefreshToken = null,
        TimeProvider? timeProvider = null,
        TimeSpan? responseWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(clock);

        _http = http;
        _time = timeProvider ?? TimeProvider.System;
        _attemptTimeout = attemptTimeout ?? DropboxResilienceOptions.DefaultAttemptTimeout;
        _completeAttemptTimeout = completeAttemptTimeout ?? DropboxResilienceOptions.DefaultCompleteAttemptTimeout;
        _responseWaitTimeout = responseWaitTimeout ?? DropboxResilienceOptions.DefaultResponseWaitTimeout;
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

    /// <summary>The clock the attempt timeout, the response-wait timer and this client's own
    /// <c>Retry-After</c> date arithmetic run on — the same instance <see cref="DropboxErrors"/> should be
    /// handed so a fake clock in a test moves the whole call, not just the send.</summary>
    internal TimeProvider Time => _time;

    /// <summary>What bounds one attempt, exposed so a caller that fetched a response under
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> can open its OWN gate, on this same clock and
    /// timeout, to bound reading the body — the send's own gate is already gone by the time the caller sees
    /// the response.</summary>
    internal TimeSpan AttemptTimeout => _attemptTimeout;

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
    /// to it.</para>
    ///
    /// <para><b>The response wait.</b> A request that is not <paramref name="replayable"/> carries the
    /// caller's body (a <c>files/upload</c>, an append): it is bounded only by the caller's token while that
    /// body streams, and by <see cref="DropboxResilienceOptions.ResponseWaitTimeout"/> from the moment its
    /// last byte is on the wire (DS §7.5). A body that faults part-way starts no wait at all.</para>
    ///
    /// <para>When either timer fires first the <see cref="OperationCanceledException"/> reaches the pipeline
    /// with the caller's token NOT cancelled, which maps to a retryable <c>StorageUnavailableException</c>
    /// that the breaker counts.</para>
    ///
    /// <para>The caller owns the returned response and must dispose it.</para></summary>
    public Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build,
        bool replayable,
        HttpCompletionOption completion,
        CancellationToken ct) =>
        SendCoreAsync(build, replayable, bounded: replayable, completion, _responseWaitTimeout, ct);

    /// <summary>The request that COMPLETES an upload session (<c>upload_session/finish</c>): replayable, and
    /// — once its (empty) body has gone out — waited on under the longer
    /// <see cref="DropboxResilienceOptions.CompleteAttemptTimeout"/> rather than the ordinary response-wait
    /// timeout, because Dropbox assembles the whole object before it answers — minutes, for a multi-gigabyte
    /// session — and a finish cut off early is retried into a session Dropbox has already closed.</summary>
    public Task<HttpResponseMessage> SendCompletionAsync(
        Func<HttpRequestMessage> build,
        HttpCompletionOption completion,
        CancellationToken ct) =>
        SendCoreAsync(build, replayable: true, bounded: false, completion, _completeAttemptTimeout, ct);

    private async Task<HttpResponseMessage> SendCoreAsync(
        Func<HttpRequestMessage> build,
        bool replayable,
        bool bounded,
        HttpCompletionOption completion,
        TimeSpan responseWaitTimeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var response = await SendOnceAsync(build, bounded, completion, responseWaitTimeout, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !replayable)
        {
            return response;
        }

        // A second 401 is a real credential problem, and a loop would spend the refresh token on it.
        response.Dispose();
        _tokens.Invalidate();
        return await SendOnceAsync(build, bounded, completion, responseWaitTimeout, ct).ConfigureAwait(false);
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

    /// <summary>One send. The token fetch is always bounded by the ordinary attempt timeout. What bounds the
    /// send itself then splits: <paramref name="bounded"/> reuses that same gate for the whole send — right
    /// for a request with no caller body, or a small rebuildable JSON one — while an unbounded send is
    /// unbounded only until <see cref="ResponseWaitContent"/> reports the body fully written, from which point
    /// <paramref name="responseWaitTimeout"/> governs the wait for a response (DS §7.5).</summary>
    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<HttpRequestMessage> build,
        bool bounded,
        HttpCompletionOption completion,
        TimeSpan responseWaitTimeout,
        CancellationToken ct)
    {
        // Disposed when this returns: the timer stops, and nothing handed back is tied to it.
        using var attempt = Attempt(_attemptTimeout, ct);

        var token = await _tokens.GetAccessTokenAsync(attempt.Token).ConfigureAwait(false);

        using var request = build();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (bounded)
        {
            return await _http.SendAsync(request, completion, attempt.Token).ConfigureAwait(false);
        }

        return await SendWithResponseWaitAsync(request, completion, responseWaitTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a request whose content — if any — is the caller's own body: the send is bounded only
    /// by <paramref name="ct"/> while the body streams, and by <paramref name="responseWaitTimeout"/>, on
    /// <see cref="_time"/>, once <see cref="ResponseWaitContent"/> reports every byte of it written.</summary>
    private async Task<HttpResponseMessage> SendWithResponseWaitAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion,
        TimeSpan responseWaitTimeout,
        CancellationToken ct)
    {
        if (request.Content is null)
        {
            return await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
        }

        using var gate = new TimedGate(_time, responseWaitTimeout, ct);
        request.Content = new ResponseWaitContent(request.Content, gate.Arm);

        return await _http.SendAsync(request, completion, gate.Token).ConfigureAwait(false);
    }

    private TimedGate Attempt(TimeSpan timeout, CancellationToken ct) => TimedGate.Armed(_time, timeout, ct);
}
