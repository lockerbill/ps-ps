using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Uploads;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace Psps.Adapters.GoogleDrive;

/// <summary>One Drive resumable upload in progress (DS §6.2, §7.3). Drive's protocol is a session URI plus a
/// sequence of PUTs, each carrying <c>Content-Range</c> and each answered with <c>308</c> and the range the
/// provider has committed — so the provider itself is the authority on where the object ends, which is what
/// makes <see cref="RewindAsync"/> able to close ADR-0017's crash window rather than fail on it.
///
/// <para>Every chunk but the last must be a multiple of <c>ChunkAlignment</c> (256 KiB), and Core's parts are
/// whatever size the client chose, so a part is re-cut by <see cref="ChunkAligner"/>: the aligned bytes go out
/// and the remainder — always under 256 KiB — is carried in memory and prepended to the next part. That tail
/// is the ONLY thing this session buffers; the chunks are windows onto the caller's own stream.</para>
///
/// <para>No running MD5 is kept: Drive reports the object's <c>md5Checksum</c> at completion, so unlike the
/// S3 session there is no hash state to carry across a restart (ADR-0016). The optional <c>md5</c>
/// argument exists only for <see cref="GoogleDriveAdapter.PutAsync"/>'s single-caller use of
/// this session — a session Core drives spans restarts, and an in-memory hash it cannot serialise would be
/// wrong.</para></summary>
internal sealed class GoogleDriveUploadSession : IUploadSession
{
    private const int StateVersion = 1;

    private const string Provider = GoogleDriveErrors.Provider;

    /// <summary>What <see cref="PutResult.ProviderHashKind"/> carries: Drive's <c>md5Checksum</c> is a plain
    /// MD5 of the stored bytes (ADR-0016).</summary>
    private const string Md5Kind = "md5";

    /// <summary>Drive's "resume incomplete": the chunk landed, here is what I hold. Not a redirect, despite
    /// the number, and it carries no <c>Location</c>.</summary>
    private const int ResumeIncomplete = 308;

    private readonly GoogleDriveClient _client;
    private readonly GoogleDrivePipeline _pipeline;
    private readonly GoogleDriveLimits _limits;
    private readonly string _uri;
    private readonly string _path;
    private readonly string? _contentType;
    private readonly string? _mtime;
    private readonly long? _total;
    private readonly IncrementalMd5? _md5;

    private byte[] _tail;
    private long _sent;
    private long _skip;
    private int _nextPart;
    private bool _finished;

    /// <summary>The finished resource, when the probe found that Drive had ALREADY completed this upload —
    /// the final PUT landed and its answer was lost on the way back (a crash, a dropped connection).
    /// <see cref="CompleteAsync"/> then reports it instead of asking a session URI that is spent.
    ///
    /// <para>In memory only, and correct to leave out of the serialised state precisely because it is
    /// re-derived: every rehydration goes through <see cref="RewindAsync"/>, whose probe asks Drive the same
    /// question again (DS §6.2). A field that could NOT be re-derived would have to be persisted.</para></summary>
    private DriveFile? _completed;

    private GoogleDriveUploadSession(
        GoogleDriveClient client,
        GoogleDrivePipeline pipeline,
        GoogleDriveLimits limits,
        SessionState state,
        byte[] tail,
        IncrementalMd5? md5)
    {
        _client = client;
        _pipeline = pipeline;
        _limits = limits;
        _uri = state.Uri!;
        _path = state.Path!;
        _contentType = state.ContentType;
        _mtime = state.Mtime;
        _total = state.Total;
        _md5 = md5;
        _tail = tail;
        _sent = state.Sent;
        _skip = state.Skip;
        _nextPart = state.NextPart;
    }

    /// <summary>What Core has handed over and had hashed: everything Drive holds, plus the tail this session
    /// is carrying, minus the bytes Drive took that the index never recorded (see <see cref="RewindAsync"/>).</summary>
    public long BytesAccepted => _sent + _tail.Length - _skip;

    public int NextPartNumber => _nextPart;

    /// <summary>False: Drive's resumable protocol is a single append-only byte stream, so a part can only be
    /// written where the previous one ended — and Core forwards in order for every adapter anyway (DS §6.2).</summary>
    public bool SupportsUnorderedParts => false;

    /// <summary>Opens the session: <c>POST …?uploadType=resumable</c> with the object's metadata as the body
    /// and its type (and size, when known) in the <c>X-Upload-Content-*</c> headers. The answer's
    /// <c>Location</c> is the session URI every later request goes to — it is the only thing that identifies
    /// the upload, which is why it is the first thing the serialised state carries.</summary>
    public static async Task<GoogleDriveUploadSession> BeginAsync(
        GoogleDriveClient client,
        GoogleDrivePipeline pipeline,
        GoogleDriveLimits limits,
        ProviderPath path,
        string parentId,
        long? totalLength,
        PutOptions options,
        IncrementalMd5? md5,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        var endpoint = client.UploadUri("resumable", GoogleDriveQueries.UploadFields);
        var metadata = GoogleDriveAdapter.Metadata(path.Name, parentId, options).ToJsonString();
        var contentType = string.IsNullOrEmpty(options.ContentType) ? GoogleDriveLimits.DefaultFileMime : options.ContentType;

        var location = await pipeline.ExecuteAsync(
            async token =>
            {
                // Rebuilt on every attempt: an HttpRequestMessage cannot be sent twice, and the initiate is
                // one of the few calls here small enough to retry at all (DS §5.3).
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(metadata, Encoding.UTF8, "application/json"),
                };

                request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", contentType);
                if (totalLength is { } total)
                {
                    request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", Text(total));
                }

                using var message = await client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!message.IsSuccessStatusCode)
                {
                    throw await GoogleDriveErrors.FromResponseAsync(message, "begin resumable upload", token).ConfigureAwait(false);
                }

                return message.Headers.Location is { } value
                    ? (value.IsAbsoluteUri ? value : new Uri(new Uri(endpoint), value)).ToString()
                    : null;
            },
            retry: true,
            "begin resumable upload",
            ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(location))
        {
            throw new StorageException(Provider, "begin resumable upload failed: the provider returned no session URI.");
        }

        // Every later chunk of the caller's bytes goes to this URI, so it is held to what OneDrive's upload
        // URL is (GraphJson.IsUploadUrl): absolute HTTPS, after a relative Location has been resolved above.
        // The URI itself stays out of the message — it is a capability for the upload.
        if (!IsSessionUri(location))
        {
            throw new StorageUnavailableException(Provider, "begin resumable upload failed: the provider's session URI is not an absolute https URI.");
        }

        var state = new SessionState(
            StateVersion,
            location,
            path.Value,
            Sent: 0,
            Tail: "",
            totalLength,
            contentType,
            options.Mtime is { } mtime ? GoogleDriveAdapter.Rfc3339(mtime) : null,
            NextPart: 1,
            Skip: 0);

        return new GoogleDriveUploadSession(client, pipeline, limits, state, [], md5);
    }

    /// <summary>Rehydrates a session from <c>uploads.provider_session_json</c>. Deliberately synchronous and
    /// deliberately silent: the session URI is all that identifies the upload, and asking Drive whether it is
    /// still alive is exactly what the <see cref="RewindAsync"/> Core calls next already does (DS §6.2).</summary>
    public static GoogleDriveUploadSession Resume(
        GoogleDriveClient client,
        GoogleDrivePipeline pipeline,
        GoogleDriveLimits limits,
        string serializedState)
    {
        var state = ParseState(serializedState);

        byte[] tail;
        try
        {
            tail = Convert.FromBase64String(state.Tail!);
        }
        catch (FormatException ex)
        {
            throw new StorageException(Provider, "invalid upload session state.", inner: ex);
        }

        return new GoogleDriveUploadSession(client, pipeline, limits, state, tail, md5: null);
    }

    /// <summary>Forwards one part: the carried tail then the caller's content, re-cut onto the 256 KiB grid
    /// and sent as chunk PUTs. Nothing about the session moves until every chunk has been acknowledged and
    /// the caller's stream has been read to its end — a part that fails leaves the session exactly where it
    /// was, so Core can re-send the same part number at the same boundary.</summary>
    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        EnsureOpen();

        if (partNumber != _nextPart)
        {
            throw new StorageException(Provider, $"expected part {Text(_nextPart)} but got {Text(partNumber)}.");
        }

        if (_completed is not null)
        {
            throw new StorageException(Provider, "the provider has already completed this upload; no more parts can be written.");
        }

        // A re-sent part has to be long enough to cover the bytes the provider took before the index lost
        // track of them (see RewindAsync). It always is when the client re-sends the same part, but an S3
        // session picks its own part sizes, so a shorter one is reachable — and must not leave the aligner to
        // raise an ArgumentOutOfRangeException out of an adapter that may only throw StorageException.
        if (_skip > _tail.Length + length)
        {
            throw new StorageException(
                Provider,
                $"part {Text(partNumber)} is {Text(length)} bytes, too short to re-send the {Text(_skip)} the provider already holds.");
        }

        var body = new GoogleDriveBodyStream(content, length, _md5);
        var aligner = new ChunkAligner(_tail, body, length, _skip, _limits.ChunkAlignment, _limits.ChunkSize);
        var sent = _sent;
        byte[] tail;

        try
        {
            // Bytes Drive already holds: read from the caller so Core's hashing stream still sees them
            // (DS §6.2), then dropped instead of being sent twice.
            await aligner.SkipAsync(ct).ConfigureAwait(false);

            while (aligner.NextChunk() is { } chunk)
            {
                sent = await SendChunkAsync(sent, chunk, ct).ConfigureAwait(false);
            }

            tail = await aligner.FinishAsync(ct).ConfigureAwait(false);

            if (body.BytesRead != length)
            {
                throw new StorageException(Provider, $"part length mismatch: expected {Text(length)} got {Text(body.BytesRead)}.");
            }

            await body.DrainAsync("part", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "part");
        }

        _sent = sent;
        _tail = tail;
        _skip = 0;
        _nextPart = partNumber + 1;
        return new PartResult(partNumber, length, null);
    }

    /// <summary>Puts the session back on the boundary the index recorded (DS §6.2, ADR-0017) by asking Drive
    /// what it actually holds: a <c>Content-Length: 0</c> PUT with <c>Content-Range: bytes */…</c>, which
    /// Drive answers with the committed range.
    ///
    /// <para>Four answers, four meanings. Equal to what the state recorded — the ordinary resume, and a
    /// no-op. MORE than the state recorded — the crash window: a chunk reached Drive and its index commit was
    /// lost, so the session skips forward instead of throwing the upload away, and the bytes the client is
    /// about to re-send are read from it (Core hashes them) but not forwarded a second time. FEWER —
    /// corruption: the hash state describes bytes the provider does not have, which no rewind can fix, so it
    /// fails closed and Core answers 409 <c>UploadCorrupted</c>. And <c>200</c>/<c>201</c> with the resource —
    /// the far end of the same crash window, where the completing PUT landed and its answer was lost: the
    /// session adopts the finished object so <see cref="CompleteAsync"/> can report it, rather than calling a
    /// good upload corrupt.</para>
    ///
    /// <para>Like S3's session this accepts only the serialised position. Core writes
    /// <c>provider_session_json</c>, <c>bytes_received</c> and <c>next_part</c> in one transaction and rewinds
    /// to exactly that row's values, so any other position is one this session cannot account for.</para></summary>
    public async Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesAccepted);
        ArgumentOutOfRangeException.ThrowIfLessThan(nextPartNumber, 1);
        EnsureOpen();

        if (bytesAccepted != BytesAccepted)
        {
            throw new StorageException(
                Provider,
                $"unreachable boundary: this upload session stands at {Text(BytesAccepted)} bytes, not {Text(bytesAccepted)}.");
        }

        var probe = await ProbeAsync(ct).ConfigureAwait(false);

        if (probe.Finished is { } finished)
        {
            // Drive has the whole object already. Nothing moves — BytesAccepted must still be the position
            // Core asked for — and CompleteAsync reports this resource instead of PUTting to a spent URI.
            _completed = finished;
            _nextPart = nextPartNumber;
            return;
        }

        var committed = probe.Committed!.Value;

        if (committed < _sent)
        {
            throw new StorageException(
                Provider,
                $"the provider holds fewer bytes ({Text(committed)}) than this upload recorded ({Text(_sent)}).");
        }

        // The skip accumulates against the logical position, so a second rewind to the same boundary — which
        // now reports committed == _sent — adds nothing and the call stays idempotent.
        _skip += committed - _sent;
        _sent = committed;
        _nextPart = nextPartNumber;
    }

    /// <summary>Finishes the object: one last PUT carrying the tail and, for the first time, the real total.
    /// With an empty tail that is the status probe's own shape (<c>bytes */total</c>), which Drive answers
    /// with the finished resource — the same request that completes a zero-byte upload. This is the ONLY
    /// request that ever declares the total, so an object is finished here and nowhere else: a chunk that
    /// quoted the total would finish it mid-part, and Core's completion — a separate request, after a
    /// rehydration — would then arrive at a session URI Drive had already spent.</summary>
    public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();

        if (_skip != 0)
        {
            throw new StorageException(
                Provider,
                $"cannot complete: the provider is {Text(_skip)} bytes ahead of what the index recorded, and those bytes have not been hashed.");
        }

        var total = _sent + _tail.Length;
        var range = _tail.Length == 0
            ? $"bytes */{Text(total)}"
            : $"bytes {Text(_sent)}-{Text(total - 1)}/{Text(total)}";

        // Unless the probe already found the object finished (see RewindAsync): that session URI is spent,
        // and asking it again would answer 404 and turn a good upload into a lost session.
        var created = _completed ?? await _pipeline.ExecuteAsync(
            async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, _uri) { Content = Body(_tail, range) };
                using var message = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                return message.IsSuccessStatusCode
                    ? await ResourceAsync(message, "complete resumable upload", token).ConfigureAwait(false)
                    : throw await GoogleDriveErrors.FromSessionResponseAsync(message, "complete resumable upload", token).ConfigureAwait(false);
            },
            retry: false,
            "complete resumable upload",
            ct).ConfigureAwait(false);

        // From here the object exists on Drive whatever its resource says, so the session is spent.
        _finished = true;

        if (created?.Id is not { Length: > 0 } id)
        {
            throw new StorageException(Provider, "complete resumable upload failed: the provider returned no id.");
        }

        if (created.Size is { } size && size != total)
        {
            throw new StorageException(
                Provider,
                $"the completed object's size is {Text(size)}, not the {Text(total)} bytes uploaded.");
        }

        var md5 = created.Md5Checksum is { Length: > 0 } hash ? hash : null;

        return new PutResult(
            GoogleDriveRefs.ToRef(id),
            total,
            md5,
            created.Sha256Checksum is { Length: > 0 } sha ? sha : null,
            md5,
            ETag: null,
            ProviderHashKind: md5 is null ? null : Md5Kind);
    }

    /// <summary>Cancels the session with a <c>DELETE</c> of its URI. Best effort on purpose: Drive keeps no
    /// partial object for a resumable upload, so a session URI it will not drop leaks nothing but itself and
    /// expires on its own — failing a caller's teardown over that would be worse than letting it lapse.</summary>
    public async Task AbortAsync(CancellationToken ct)
    {
        if (_finished)
        {
            return;
        }

        try
        {
            await _pipeline.ExecuteAsync(
                async token =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Delete, _uri);
                    using var message = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                    return message.IsSuccessStatusCode
                        ? true
                        : throw await GoogleDriveErrors.FromSessionResponseAsync(message, "abort resumable upload", token).ConfigureAwait(false);
                },
                retry: true,
                "abort resumable upload",
                ct).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // Already gone, refused, or unreachable — see the summary: there is nothing left to clean up.
        }

        _finished = true;
    }

    /// <summary>Only meaningful while the session is open: after a complete or an abort there is no provider
    /// state left for the returned JSON to point at, and persisting it would give Core a row it could later
    /// "resume" into a session URI Drive has already dropped.</summary>
    public string Serialize()
    {
        EnsureOpen();

        return JsonSerializer.Serialize(new SessionState(
            StateVersion,
            _uri,
            _path,
            _sent,
            Convert.ToBase64String(_tail),
            _total,
            _contentType,
            _mtime,
            _nextPart,
            _skip));
    }

    public ValueTask DisposeAsync()
    {
        // Deliberately does not abort: a disposed session may be resumed later from its serialised state.
        return ValueTask.CompletedTask;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A request body with an explicit <c>Content-Range</c>. Added unvalidated because the protocol
    /// uses forms <see cref="System.Net.Http.Headers.ContentRangeHeaderValue"/> cannot represent —
    /// <c>bytes */*</c> above all.</summary>
    private static ByteArrayContent Body(byte[] payload, string contentRange)
    {
        var content = new ByteArrayContent(payload);
        content.Headers.ContentLength = payload.Length;
        content.Headers.TryAddWithoutValidation("Content-Range", contentRange);
        return content;
    }

    /// <summary>The committed byte count out of a <c>308</c>: Drive reports it as <c>Range: bytes=0-N</c>, and
    /// omits the header entirely when it holds nothing yet.</summary>
    private static long CommittedBytes(HttpResponseMessage response, string operation)
    {
        const string Prefix = "bytes=0-";

        if (!response.Headers.TryGetValues("Range", out var values))
        {
            return 0;
        }

        foreach (var value in values)
        {
            var span = value.AsSpan().Trim();
            if (span.StartsWith(Prefix, StringComparison.Ordinal) &&
                long.TryParse(span[Prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var last))
            {
                return last + 1;
            }
        }

        throw new StorageException(Provider, $"{operation} failed: the provider's committed range could not be read.");
    }

    private static SessionState ParseState(string serialized)
    {
        SessionState? state;
        try
        {
            state = JsonSerializer.Deserialize<SessionState>(serialized);
        }
        catch (JsonException ex)
        {
            throw new StorageException(Provider, "invalid upload session state.", inner: ex);
        }

        if (state is null || state.V != StateVersion || string.IsNullOrEmpty(state.Uri) || string.IsNullOrEmpty(state.Path) ||
            state.Tail is null || state.Sent < 0 || state.NextPart < 1 || state.Skip < 0 || state.Skip > state.Sent ||
            state.Total < state.Sent)
        {
            throw new StorageException(Provider, "invalid upload session state.");
        }

        // A well-formed state that nonetheless cannot name a live Drive session (a plain-HTTP or relative
        // URI — BeginAsync never persists one) is a session lost, not corruption: Core starts the upload over.
        if (!IsSessionUri(state.Uri))
        {
            throw new StorageSessionLostException(Provider, "the upload session's URI is not an absolute https URI; it cannot be resumed.");
        }

        return state;
    }

    /// <summary>The session-URI rule, shared by <see cref="BeginAsync"/> and <see cref="ParseState"/>: absolute
    /// and HTTPS — the same check as OneDrive's <c>GraphJson.IsUploadUrl</c>.</summary>
    private static bool IsSessionUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>Sends one aligned chunk and returns what Drive holds after it. The chunk is the caller's
    /// forward-only body, so it enters the pipeline with the retry off (DS §5.3) — Core re-sends the part,
    /// and the probe on the next resume reconciles whatever did land.</summary>
    private async Task<long> SendChunkAsync(long offset, ChunkAligner.Chunk chunk, CancellationToken ct)
    {
        var end = offset + chunk.Length - 1;

        // Always '*', never the total, even for the chunk that happens to carry the object's last byte:
        // quoting the total would finish the object HERE, and the completion Core records separately would
        // then arrive at a session URI Drive has already spent. Only CompleteAsync declares the total.
        var content = new StreamContent(chunk.Body);
        content.Headers.ContentLength = chunk.Length;
        content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {Text(offset)}-{Text(end)}/*");

        using var request = new HttpRequestMessage(HttpMethod.Put, _uri) { Content = content };

        var committed = await _pipeline.ExecuteAsync(
            async token =>
            {
                using var message = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if ((int)message.StatusCode == ResumeIncomplete)
                {
                    return CommittedBytes(message, "write part");
                }

                throw message.IsSuccessStatusCode
                    ? new StorageException(Provider, "write part failed: the provider closed the upload before it was complete.")
                    : await GoogleDriveErrors.FromSessionResponseAsync(message, "write part", token).ConfigureAwait(false);
            },
            retry: false,
            "write part",
            ct).ConfigureAwait(false);

        return committed == end + 1
            ? committed
            : throw new StorageUnavailableException(
                Provider,
                $"write part failed: the provider committed {Text(committed)} bytes, not the {Text(end + 1)} the chunk filled.");
    }

    /// <summary>Drive's file resource out of a response. Reading it is outside the client library's own error
    /// handling, so a 2xx whose body is not Drive's JSON — a captive portal, a proxy error page — needs
    /// mapping of its own, or a raw Google/JSON exception would escape an adapter allowed to throw only
    /// <see cref="StorageException"/> (DS §5.4).</summary>
    private async Task<DriveFile> ResourceAsync(HttpResponseMessage message, string operation, CancellationToken ct)
    {
        try
        {
            return await _client.Service.DeserializeResponse<DriveFile>(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw GoogleDriveErrors.Map(ex, operation);
        }
    }


    /// <summary>Asks Drive how much of the object it holds. A body-less request, so unlike a chunk it is safe
    /// for the pipeline to retry.</summary>
    private async Task<Probe> ProbeAsync(CancellationToken ct)
    {
        var range = $"bytes */{(_total is { } total ? Text(total) : "*")}";

        return await _pipeline.ExecuteAsync(
            async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, _uri) { Content = Body([], range) };
                using var message = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if ((int)message.StatusCode == ResumeIncomplete)
                {
                    return new Probe(CommittedBytes(message, "probe upload session"), null);
                }

                // 200/201: Drive answers a status query on an upload it has already finished with the
                // resource itself. That is the other half of the crash window — the completing PUT landed and
                // its answer was lost — so the session ADOPTS the object instead of calling a good upload
                // corrupt.
                return message.IsSuccessStatusCode
                    ? new Probe(null, await ResourceAsync(message, "probe upload session", token).ConfigureAwait(false))
                    : throw await GoogleDriveErrors.FromSessionResponseAsync(message, "probe upload session", token).ConfigureAwait(false);
            },
            retry: true,
            "probe upload session",
            ct).ConfigureAwait(false);
    }

    /// <summary>What the status probe found: how much Drive holds, or the finished resource when Drive has
    /// already completed the upload.</summary>
    private sealed record Probe(long? Committed, DriveFile? Finished);

    private void EnsureOpen()
    {
        if (_finished)
        {
            throw new StorageException(Provider, "upload session is already completed or aborted.");
        }
    }

    /// <summary>What <c>uploads.provider_session_json</c> holds. <c>tail</c> is base64 and always under one
    /// <c>ChunkAlignment</c>; <c>skip</c> is the crash-window reconciliation of <see cref="RewindAsync"/>.</summary>
    internal sealed record SessionState(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("uri")] string? Uri,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("sent")] long Sent,
        [property: JsonPropertyName("tail")] string? Tail,
        [property: JsonPropertyName("total")] long? Total,
        [property: JsonPropertyName("contentType")] string? ContentType,
        [property: JsonPropertyName("mtime")] string? Mtime,
        [property: JsonPropertyName("nextPart")] int NextPart,
        [property: JsonPropertyName("skip")] long Skip);
}
