using System.Net;
using System.Net.Http.Headers;
using Psps.Core.Auth;
using Psps.Core.Time;

namespace Psps.Adapters.OneDrive;

/// <summary>One OneDrive account's authenticated Graph client (DS §7.4): an <see cref="HttpClient"/> and a
/// <see cref="RefreshTokenSource"/>, and the URL builders for Graph's two ways of naming an item.
///
/// <para>No <c>Microsoft.Graph</c> SDK. The adapter speaks about a dozen endpoints, its upload bodies are
/// forward-only streams whose retry policy it must own itself (DS §5.3), and the generated client would add
/// a second retry loop against a quota the pipeline is already rationing — the same reason the Drive
/// adapter switches the Google library's retries off and the S3 adapter switches the AWS SDK's off.</para>
///
/// <para><b>Graph names an item two ways.</b> By id (<see cref="ItemById"/>, <c>/items/{id}</c>) — which is
/// what a <see cref="Psps.Core.Abstractions.Storage.ProviderRef"/> holds, because an id survives a move —
/// and by path (<see cref="ItemByPath"/>, <c>/root:/a/b.txt</c>), which is how an object is first addressed
/// before anything knows its id. A sub-resource of a path-addressed item needs the closing colon
/// (<c>/root:/a/b.txt:/content</c>), which <see cref="PathResource"/> gets right so no caller has
/// to.</para>
///
/// <para><b>The 401 replay.</b> Graph can refuse a token this process still considers valid — a revoked
/// session, a rotated key, a clock skew. <see cref="SendAsync"/> answers that once: it invalidates the
/// cached access token and replays the request with a fresh one. Only for a request WITHOUT a body; a
/// request carrying the caller's forward-only stream has already spent it, and a replay would send a
/// truncated body.</para></summary>
internal sealed class OneDriveClient : IDisposable
{
    /// <summary>The Graph v1.0 service root. Absolute, because the same <see cref="HttpClient"/> also talks
    /// to the Entra token endpoint, to a pre-authenticated download host and to an upload session URL — none
    /// of which live under it.</summary>
    public const string BaseUri = "https://graph.microsoft.com/v1.0";

    private readonly OneDriveConfig _config;
    private readonly HttpClient _http;
    private readonly RefreshTokenSource _tokens;
    private readonly TimeProvider _time;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _completeAttemptTimeout;
    private readonly TimeSpan _responseWaitTimeout;
    private bool _disposed;

    /// <param name="timeProvider">What the attempt timeout, the response-wait timer and a <c>Retry-After</c>
    /// HTTP-date are measured against; defaults to <see cref="TimeProvider.System"/>. A caller that also
    /// builds an <see cref="OneDrivePipeline"/> or the owning adapter should hand all three the SAME instance,
    /// or a fake clock in a test would move only part of the machinery.</param>
    /// <param name="attemptTimeout">What bounds one attempt (see <see cref="SendAsync"/>); defaults to
    /// <see cref="OneDriveResilienceOptions.DefaultAttemptTimeout"/>.</param>
    /// <param name="completeAttemptTimeout">What bounds the wait for a RESPONSE, once the completing PUT's
    /// tail has gone out, at the request that completes an upload session (see
    /// <see cref="SendRawCompletionAsync"/>); defaults to
    /// <see cref="OneDriveResilienceOptions.DefaultCompleteAttemptTimeout"/>.</param>
    /// <param name="responseWaitTimeout">What bounds the wait for a RESPONSE once a caller's body — a simple
    /// put, an upload fragment — has gone out completely (DS §7.4); defaults to
    /// <see cref="OneDriveResilienceOptions.DefaultResponseWaitTimeout"/>.</param>
    /// <param name="onRotatedRefreshToken">Handed a rotated refresh token (DS §9.1, ADR-0026); the factory
    /// wires it to <c>PartitionConfig.PersistSecret("refreshToken", …)</c> so the stored config keeps up.</param>
    public OneDriveClient(
        OneDriveConfig config,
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

        _config = config;
        _http = http;
        _time = timeProvider ?? TimeProvider.System;
        _attemptTimeout = attemptTimeout ?? OneDriveResilienceOptions.DefaultAttemptTimeout;
        _completeAttemptTimeout = completeAttemptTimeout ?? OneDriveResilienceOptions.DefaultCompleteAttemptTimeout;
        _responseWaitTimeout = responseWaitTimeout ?? OneDriveResilienceOptions.DefaultResponseWaitTimeout;
        _tokens = new RefreshTokenSource(
            http,
            config.TokenEndpoint,
            config.ClientId,
            config.ClientSecret,
            config.RefreshToken,
            // Entra's v2 endpoint wants the scopes named on a refresh as well as on the original grant.
            new Dictionary<string, string>(StringComparer.Ordinal) { ["scope"] = Scopes },
            OneDriveErrors.Map,
            clock,
            onRotatedRefreshToken);
    }

    /// <summary>What the OAuth flow asks for and what a refresh re-states. <c>Files.ReadWrite.All</c> rather
    /// than <c>Files.ReadWrite</c>: a rescan has to see content the user put in the folder by other means
    /// (FS §8.2), and on a business drive the narrower scope cannot.</summary>
    public const string Scopes = "Files.ReadWrite.All offline_access User.Read";

    /// <summary>The drive every call is rooted at: the signed-in user's own unless the partition named a
    /// specific one, which is how a SharePoint document library is addressed.</summary>
    public string DriveRoot => _config.DriveId is { Length: > 0 } driveId
        ? $"/drives/{EscapeId(driveId)}"
        : "/me/drive";


    /// <summary>The drive document itself.</summary>
    public string DriveUri(string query) => $"{BaseUri}{DriveRoot}{query}";

    /// <summary>Graph's id addressing: <c>/me/drive/items/{id}</c>.</summary>
    public string ItemById(string itemId)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemId);
        return $"{BaseUri}{DriveRoot}/items/{EscapeId(itemId)}";
    }

    /// <summary>Graph's path addressing: <c>/me/drive/root:/a/b.txt</c>, or the drive root itself when
    /// <paramref name="path"/> is empty — Graph spells THAT <c>/root</c>, with no colon.</summary>
    public string ItemByPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length == 0 ? $"{BaseUri}{DriveRoot}/root" : $"{BaseUri}{DriveRoot}/root:/{Escape(path)}";
    }

    /// <summary>A sub-resource of a path-addressed item — <c>/root:/a/b.txt:/content</c>. The closing colon
    /// is what tells Graph the path has ended and a resource name follows; without it the resource name is
    /// read as another path segment.</summary>
    public string PathResource(string path, string resource, string query = "")
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentException.ThrowIfNullOrEmpty(resource);

        return path.Length == 0
            ? $"{BaseUri}{DriveRoot}/root/{resource}{query}"
            : $"{BaseUri}{DriveRoot}/root:/{Escape(path)}:/{resource}{query}";
    }

    /// <summary>The <c>parentReference</c> that names a folder by path in a move or a copy body. Graph's
    /// reference paths are rooted at the drive (<c>/drive/root:/…</c>), not at the request URL, and the
    /// drive id goes beside them in its own field.</summary>
    public string ParentReferencePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length == 0 ? "/drive/root:" : $"/drive/root:/{Escape(path)}";
    }

    public string? DriveId => _config.DriveId;

    /// <summary>The clock the attempt timeout, the response-wait timer and this client's own
    /// <c>Retry-After</c> date arithmetic run on — the same instance <see cref="OneDriveErrors"/> should be
    /// handed so a fake clock in a test moves the whole call, not just the send.</summary>
    internal TimeProvider Time => _time;

    /// <summary>What bounds one attempt, exposed so a caller that fetched a response under
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> can open its OWN gate, on this same clock and
    /// timeout, to bound reading the body — the send's own gate is already gone by the time the caller sees
    /// the response.</summary>
    internal TimeSpan AttemptTimeout => _attemptTimeout;

    /// <summary>Sends an authenticated Graph request. <paramref name="build"/> is a factory rather than a
    /// message because a <see cref="HttpRequestMessage"/> cannot be sent twice and this may send two: a
    /// <c>401</c> on a <paramref name="replayable"/> request invalidates the cached access token and tries
    /// once more with a fresh one.
    ///
    /// <para><b>The attempt timeout.</b> The named client has no <c>HttpClient.Timeout</c> (it would cut off a
    /// slow upload's body), so each attempt is bounded here instead: the token fetch always, and — for a
    /// <paramref name="replayable"/> request, which carries no caller body — the send up to the response
    /// (its headers, for <see cref="HttpCompletionOption.ResponseHeadersRead"/>; the whole buffered body
    /// otherwise). The timer is gone once the response is handed back, so a download's stream is never tied
    /// to it.</para>
    ///
    /// <para><b>The response wait.</b> A request that is not <paramref name="replayable"/> carries the
    /// caller's body (a simple put): it is bounded only by the caller's token while that body streams, and
    /// by <see cref="OneDriveResilienceOptions.ResponseWaitTimeout"/> from the moment its last byte is on the
    /// wire (DS §7.4). A body that faults part-way starts no wait at all.</para>
    ///
    /// <para>When either timer fires first the <see cref="OperationCanceledException"/> reaches the pipeline
    /// with the caller's token NOT cancelled, which maps to a retryable <c>StorageUnavailableException</c>
    /// that the breaker counts.</para>
    ///
    /// <para>The caller owns the returned response and must dispose it.</para></summary>
    public async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build,
        bool replayable,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var response = await SendOnceAsync(build, bounded: replayable, completion, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !replayable)
        {
            return response;
        }

        // The token this process held is not the token Graph wants. Mint a new one and try exactly once
        // more: a second 401 is a real credential problem, and a loop would spend the refresh token on it.
        response.Dispose();
        _tokens.Invalidate();
        return await SendOnceAsync(build, bounded: replayable, completion, ct).ConfigureAwait(false);
    }

    /// <summary>A request over the raw client — no bearer token — for the pre-authenticated URLs Graph hands
    /// out (a download redirect, a copy monitor, an upload session). <paramref name="bounded"/> puts the send
    /// under the same attempt timeout as <see cref="SendAsync"/>; it is false only for an upload fragment,
    /// whose body is the caller's stream — bounded only by the caller's own token while it streams, and by
    /// <see cref="OneDriveResilienceOptions.ResponseWaitTimeout"/> from the moment every byte of it is on the
    /// wire (DS §7.4).</summary>
    public async Task<HttpResponseMessage> SendRawAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion,
        bool bounded,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!bounded)
        {
            return await SendWithResponseWaitAsync(request, completion, _responseWaitTimeout, ct).ConfigureAwait(false);
        }

        using var attempt = Attempt(_attemptTimeout, ct);
        return await _http.SendAsync(request, completion, attempt.Token).ConfigureAwait(false);
    }

    /// <summary>The PUT that COMPLETES an upload session, over the raw client. Its tail body is bounded only
    /// by the caller's own token while it streams; once every byte of it is on the wire the wait for a
    /// RESPONSE is bounded by the longer <see cref="OneDriveResilienceOptions.CompleteAttemptTimeout"/>, because
    /// Graph assembles the whole object before it answers, which for a multi-gigabyte upload can take
    /// minutes.</summary>
    public async Task<HttpResponseMessage> SendRawCompletionAsync(
        HttpRequestMessage request,
        HttpCompletionOption completion,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        return await SendWithResponseWaitAsync(request, completion, _completeAttemptTimeout, ct).ConfigureAwait(false);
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

    /// <summary>Percent-escapes every segment of a provider path. Graph path addressing is part of the URL,
    /// so a name carrying <c>?</c>, <c>#</c>, <c>%</c> or a space would otherwise change which item — or
    /// which resource — the request names.
    ///
    /// <para>A file NAMED <c>a!b</c> goes out as <c>a%21b</c>, where an item ID keeping its <c>!</c> raw
    /// goes out unescaped (<see cref="EscapeId"/>). Both are right and the asymmetry is deliberate: a
    /// percent-encoded <c>!</c> in a path segment decodes back to <c>!</c> before Graph matches the name, so
    /// over-escaping a name is free, while an id is an opaque token Microsoft's own examples pass raw and
    /// which nothing promises to decode.</para></summary>
    private static string Escape(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Escapes a Graph id for a URL path segment, leaving <c>!</c> alone. Drive ids
    /// (<c>b!AbC…</c>) and item ids (<c>01ABC…!123</c>) both carry one, Graph's own documentation and SDKs
    /// put it in the path unescaped, and <c>!</c> is a sub-delimiter whose percent-encoded form a scheme is
    /// NOT obliged to treat as equivalent (RFC 3986 §2.2). Everything else is escaped, so an id that ever
    /// carried a <c>/</c> or a <c>?</c> could not rewrite the URL.
    ///
    /// <para>That this differs from <see cref="Escape"/>, which does encode <c>!</c> in a NAME, is settled
    /// and not a bug: see the note there.</para></summary>
    private static string EscapeId(string id) =>
        Uri.EscapeDataString(id).Replace("%21", "!", StringComparison.Ordinal);

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<HttpRequestMessage> build,
        bool bounded,
        HttpCompletionOption completion,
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

        // A body-carrying request (a simple put): unbounded while it streams, and bounded by the
        // response-wait timeout from the moment every byte of it is on the wire (DS §7.4).
        return await SendWithResponseWaitAsync(request, completion, _responseWaitTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>Sends a request whose content is the caller's own body (a simple put, an upload fragment) or
    /// a completing PUT's tail: the send is bounded only by <paramref name="ct"/> while the body streams, and
    /// by <paramref name="responseWaitTimeout"/>, on <see cref="_time"/>, once
    /// <see cref="ResponseWaitContent"/> reports every byte of it written. Every caller sends a body — even
    /// a zero-byte object's completing PUT carries an empty one — so the bodiless branch, sent under
    /// <paramref name="ct"/> alone, is a guard rather than a path any caller takes.</summary>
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
