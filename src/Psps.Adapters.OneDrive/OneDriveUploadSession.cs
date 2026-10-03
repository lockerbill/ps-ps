using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;
using Psps.Core.Uploads;

namespace Psps.Adapters.OneDrive;

/// <summary>One Microsoft Graph resumable upload in progress (DS §6.2, §7.4). Graph's protocol is a
/// pre-authenticated <c>uploadUrl</c> plus a sequence of PUTs, each carrying <c>Content-Range</c> and each
/// answered with <c>202</c> and the range the provider still wants — so the provider itself is the authority
/// on where the object ends, which is what makes <see cref="RewindAsync"/> able to close ADR-0017's crash
/// window rather than fail on it.
///
/// <para>Every fragment but the last must be a multiple of <c>FragmentAlignment</c> (320 KiB), and Core's
/// parts are whatever size the client chose, so a part is re-cut by <see cref="ChunkAligner"/>: the aligned
/// bytes go out and the remainder — always under 320 KiB — is carried in memory and prepended to the next
/// part. That tail is the ONLY thing this session buffers; the fragments are windows onto the caller's own
/// stream.</para>
///
/// <para><b>Three things separate this from the Drive session it otherwise mirrors.</b> Graph requires the
/// object's TOTAL in every fragment's <c>Content-Range</c>, so an upload of unknown size is refused outright
/// (<see cref="AdapterCapabilities.RequiresUploadLength"/> keeps one away from this adapter in the first
/// place) — and so a fragment can finish the object, which is why an answered driveItem is ADOPTED and
/// carried in the serialised state: the URL that produced it is spent, and no later request could ask for it
/// again. The resume probe is a <c>GET uploadUrl</c> reporting <c>nextExpectedRanges</c>, not Drive's
/// zero-length PUT. And nothing sent to the upload URL may carry an <c>Authorization</c> header: the URL is
/// itself the credential, and Graph answers <c>401</c> to a request that brings a second one.</para>
///
/// <para>No running hash is kept for Core: Graph reports the object's checksum at completion, so unlike the
/// S3 session there is no hash state to carry across a restart (ADR-0016). The optional
/// <see cref="OneDriveHasher"/> exists only for <see cref="OneDriveAdapter.PutAsync"/>'s single-caller use
/// of this session — a session Core drives spans restarts, and an in-memory hash it cannot serialise would
/// be wrong.</para></summary>
internal sealed partial class OneDriveUploadSession : IUploadSession
{
    private const int StateVersion = 1;

    private const string Provider = OneDriveErrors.Provider;

    private const string BeginOperation = "begin upload session";
    private const string WriteOperation = "write part";
    private const string ProbeOperation = "probe upload session";
    private const string CompleteOperation = "complete upload session";
    private const string AbortOperation = "abort upload session";

    private readonly OneDriveClient _client;
    private readonly OneDrivePipeline _pipeline;
    private readonly OneDriveLimits _limits;
    private readonly int _maxErrorBodyBytes;
    private readonly string? _hashKind;
    private readonly string _url;

    /// <summary>What the upload is OF, carried so the serialised state describes the upload and not just its
    /// position. None of the three goes on the wire after the initiate — the upload URL already knows where
    /// the object goes and what it is called — but a <c>provider_session_json</c> that said only "5 MiB into
    /// some URL" would be unreadable to an operator looking at a stuck upload.</summary>
    private readonly string _path;
    private readonly string? _contentType;
    private readonly string? _mtime;
    private readonly long _total;
    private readonly OneDriveHasher? _hasher;

    private byte[] _tail;
    private long _sent;
    private long _skip;
    private int _nextPart;
    private bool _finished;

    /// <summary>The finished driveItem, PARSED, when a FRAGMENT has already completed the object — which
    /// happens whenever the total lands exactly on the 320 KiB grid, and is therefore the ordinary path for
    /// a round-sized file rather than an edge case.
    ///
    /// <para>Persisted in the serialised state, unlike the Drive session's equivalent, precisely because it
    /// cannot be re-derived: Drive answers a status probe on a finished upload with the resource, while a
    /// spent Graph upload URL answers <c>404</c>. Losing it would turn a good upload into a lost
    /// session.</para>
    ///
    /// <para>A <see cref="JsonNode"/> rather than the response text, because <see cref="Serialize"/> runs
    /// OUTSIDE the pipeline — Core calls it the moment <see cref="WritePartAsync"/> returns — and parsing
    /// there would let a <see cref="JsonException"/> escape an adapter that may throw only
    /// <see cref="StorageException"/> (DS §5.4). The parse therefore happens at adoption, inside the pipeline
    /// call that maps it, exactly as the Drive session adopts an already-deserialised resource.</para></summary>
    private JsonNode? _item;

    private OneDriveUploadSession(
        OneDriveClient client,
        OneDrivePipeline pipeline,
        OneDriveLimits limits,
        int maxErrorBodyBytes,
        string? hashKind,
        SessionState state,
        byte[] tail,
        OneDriveHasher? hasher)
    {
        _client = client;
        _pipeline = pipeline;
        _limits = limits;
        _maxErrorBodyBytes = maxErrorBodyBytes;
        _hashKind = hashKind;
        _url = state.Url!;
        _path = state.Path!;
        _contentType = state.ContentType;
        _mtime = state.Mtime;
        _total = state.Total;
        _hasher = hasher;
        _tail = tail;
        _sent = state.Sent;
        _skip = state.Skip;
        _nextPart = state.NextPart;
        _item = state.Item;
    }

    /// <summary>What Core has handed over and had hashed: everything Graph holds, plus the tail this session
    /// is carrying, minus the bytes Graph took that the index never recorded (see <see cref="RewindAsync"/>).</summary>
    public long BytesAccepted => _sent + _tail.Length - _skip;

    public int NextPartNumber => _nextPart;

    /// <summary>False: a resumable upload is a single append-only byte stream, so a part can only be written
    /// where the previous one ended — and Core forwards in order for every adapter anyway (DS §6.2).</summary>
    public bool SupportsUnorderedParts => false;

    /// <summary>Opens the session: <c>POST {ItemByPath}:/createUploadSession</c> with the conflict behaviour,
    /// the name and the mtime as the body. The answer's <c>uploadUrl</c> is where every later request goes.
    ///
    /// <para>A null <paramref name="totalLength"/> is refused before anything is sent. Graph's fragment
    /// <c>Content-Range</c> must carry the object's total on EVERY request, which an upload of unknown size
    /// can never supply; <see cref="AdapterCapabilities.RequiresUploadLength"/> already keeps such an upload
    /// out of placement (ADR-0023), so this is the backstop and not a path Core is expected to
    /// take.</para></summary>
    public static async Task<OneDriveUploadSession> BeginAsync(
        OneDriveClient client,
        OneDrivePipeline pipeline,
        OneDriveLimits limits,
        string? hashKind,
        ProviderPath path,
        string fullPath,
        long? totalLength,
        PutOptions options,
        OneDriveHasher? hasher,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);

        if (totalLength is not { } total)
        {
            throw new StorageNotSupportedException(
                Provider,
                "begin resumable upload failed: Microsoft Graph needs the object's total size up front, and this upload did not declare one.");
        }

        var endpoint = client.PathResource(fullPath, "createUploadSession");
        var payload = Metadata(path.Name, options);

        var body = await pipeline.ExecuteAsync(
            async token =>
            {
                // A factory, not a message: the initiate's body is a small JSON document that can be rebuilt,
                // so this is one of the few upload calls the pipeline may retry at all (DS §5.3).
                using var response = await client
                    .SendAsync(() => GraphRequests.Json(HttpMethod.Post, endpoint, payload), replayable: true, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                using var read = TimedGate.Armed(client.Time, client.AttemptTimeout, token);

                return response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false)
                    : throw await OneDriveErrors.FromResponseAsync(response, BeginOperation, client.Time, maxErrorBodyBytes, read.Token).ConfigureAwait(false);
            },
            retry: true,
            BeginOperation,
            ct).ConfigureAwait(false);

        var state = new SessionState(
            StateVersion,
            GraphJson.ReadUploadUrl(body, BeginOperation),
            path.Value,
            Sent: 0,
            Tail: "",
            total,
            string.IsNullOrEmpty(options.ContentType) ? OneDriveLimits.DefaultFileMime : options.ContentType,
            options.Mtime is { } mtime ? GraphRequests.Rfc3339(mtime) : null,
            NextPart: 1,
            Skip: 0,
            Item: null);

        return new OneDriveUploadSession(client, pipeline, limits, maxErrorBodyBytes, hashKind, state, [], hasher);
    }

    /// <summary>Rehydrates a session from <c>uploads.provider_session_json</c>. Deliberately synchronous and
    /// deliberately silent: the upload URL is all that identifies the upload, and asking Graph whether it is
    /// still alive is exactly what the <see cref="RewindAsync"/> Core calls next already does (DS §6.2).</summary>
    public static OneDriveUploadSession Resume(
        OneDriveClient client,
        OneDrivePipeline pipeline,
        OneDriveLimits limits,
        string? hashKind,
        string serializedState,
        int maxErrorBodyBytes = OneDriveResilienceOptions.DefaultMaxErrorBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(limits);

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

        // Two things this session can never have written, refused where the state is read rather than
        // wherever they would first hurt. A tail is the remainder that could NOT be sent, so it is shorter
        // than one alignment unit; and the two together cannot exceed the total the upload declared — a
        // state that says otherwise would have the completing PUT quote a range past the end of the object.
        //
        // What is deliberately NOT asserted is that `sent` lands on the 320 KiB grid. It usually does, but
        // Graph does not promise it: an interrupted fragment can leave `nextExpectedRanges` at any offset,
        // and RewindAsync writes exactly that value into `_sent`. Refusing it here would reject a state the
        // PROVIDER produced and throw away a resumable multi-gigabyte upload — a real failure traded for
        // protection that RewindAsync's boundary narrowing and CompleteAsync's total check already give.
        if (tail.Length >= limits.FragmentAlignment || state.Sent + tail.Length > state.Total)
        {
            throw new StorageException(Provider, "invalid upload session state.");
        }

        return new OneDriveUploadSession(client, pipeline, limits, maxErrorBodyBytes, hashKind, state, tail, hasher: null);
    }

    /// <summary>Forwards one part: the carried tail then the caller's content, re-cut onto the 320 KiB grid
    /// and sent as fragment PUTs. Nothing about the session moves until every fragment has been acknowledged
    /// and the caller's stream has been read to its end — a part that fails leaves the session exactly where
    /// it was, so Core can re-send the same part number at the same boundary.</summary>
    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        EnsureOpen();

        if (partNumber != _nextPart)
        {
            throw new StorageException(Provider, $"expected part {Text(_nextPart)} but got {Text(partNumber)}.");
        }

        if (_item is not null)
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

        var body = new OneDriveBodyStream(content, length, _hasher);
        var aligner = new ChunkAligner(_tail, body, length, _skip, _limits.FragmentAlignment, _limits.FragmentSize);
        var sent = _sent;
        JsonNode? item = null;
        byte[] tail;

        try
        {
            // Bytes Graph already holds: read from the caller so Core's hashing stream still sees them
            // (DS §6.2), then dropped instead of being sent twice.
            await aligner.SkipAsync(ct).ConfigureAwait(false);

            while (item is null && aligner.NextChunk() is { } fragment)
            {
                var answer = await SendFragmentAsync(sent, fragment, ct).ConfigureAwait(false);
                sent = answer.Sent;
                item = answer.Item;
            }

            tail = await aligner.FinishAsync(ct).ConfigureAwait(false);

            if (body.BytesRead != length)
            {
                throw new StorageException(Provider, $"part length mismatch: expected {Text(length)} got {Text(body.BytesRead)}.");
            }

            await body.DrainAsync("part", ct).ConfigureAwait(false);

            // A fragment may only finish the object once every byte of it has gone out. Anything else is the
            // provider and this session disagreeing about where the object ends.
            if (item is not null && (sent - _sent != aligner.Sendable || tail.Length != 0))
            {
                throw new StorageException(Provider, $"{WriteOperation} failed: the provider completed the upload before the part had been sent.");
            }
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "part");
        }

        _sent = sent;
        _tail = tail;
        _skip = 0;
        _nextPart = partNumber + 1;
        _item = item;
        return new PartResult(partNumber, length, null);
    }

    /// <summary>Only meaningful while the session is open: after a complete or an abort there is no provider
    /// state left for the returned JSON to point at, and persisting it would give Core a row it could later
    /// "resume" into an upload URL Graph has already dropped.</summary>
    public string Serialize()
    {
        EnsureOpen();

        return JsonSerializer.Serialize(new SessionState(
            StateVersion,
            _url,
            _path,
            _sent,
            Convert.ToBase64String(_tail),
            _total,
            _contentType,
            _mtime,
            _nextPart,
            _skip,
            _item));
    }

    public ValueTask DisposeAsync()
    {
        // Deliberately does not abort: a disposed session may be resumed later from its serialised state.
        return ValueTask.CompletedTask;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>What <c>createUploadSession</c> is told about the object: overwrite what is at the path, the
    /// name to give it, and — the one thing <see cref="AdapterCapabilities.PreservesMtime"/> promises — the
    /// modified time, when the caller named one. <see cref="PutOptions.UserMeta"/> is deliberately left out:
    /// the index holds it losslessly and Graph's own property bags do not (the DS §7.3 ruling).</summary>
    private static JsonObject Metadata(string name, PutOptions options)
    {
        var item = new JsonObject
        {
            ["@microsoft.graph.conflictBehavior"] = "replace",
            ["name"] = name,
        };

        if (options.Mtime is { } mtime)
        {
            item["fileSystemInfo"] = new JsonObject { ["lastModifiedDateTime"] = GraphRequests.Rfc3339(mtime) };
        }

        return new JsonObject { ["item"] = item };
    }

    /// <summary>The driveItem a fragment answered with, checked and parsed HERE — inside the pipeline call,
    /// where a <see cref="JsonException"/> becomes a <see cref="StorageException"/> (DS §5.4). The upload URL
    /// is a host Graph chose and not <c>graph.microsoft.com</c>, so a 2xx that is not Graph's JSON is a real
    /// shape to meet: an empty <c>201</c>, a proxy's HTML page, a captive portal. Adopting one unvalidated
    /// would push a raw parse failure through <see cref="Serialize"/>, which Core calls outside any mapping
    /// the instant <see cref="WritePartAsync"/> returns.</summary>
    private static JsonNode Adopted(string? body, string operation)
    {
        // Validates the driveItem's shape (an id, a name) and maps a malformed body itself; the parse below
        // then only has to turn the same text into the node the state carries.
        GraphJson.ReadItem(body, operation);

        try
        {
            return JsonNode.Parse(body!)
                ?? throw new StorageException(Provider, $"{operation} failed: the provider returned an empty driveItem.");
        }
        catch (JsonException ex)
        {
            throw OneDriveErrors.Map(ex, operation);
        }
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

        if (state is null || state.V != StateVersion || !GraphJson.IsUploadUrl(state.Url) || state.Path is null ||
            state.Tail is null || state.Sent < 0 || state.NextPart < 1 || state.Skip < 0 || state.Skip > state.Sent ||
            state.Total < state.Sent)
        {
            throw new StorageException(Provider, "invalid upload session state.");
        }

        return state;
    }

    /// <summary>Sends one aligned fragment and reports where the object stands after it. The fragment is the
    /// caller's forward-only body, so it enters the pipeline with the retry off (DS §5.3) — Core re-sends the
    /// part, and the probe on the next resume reconciles whatever did land.</summary>
    private async Task<Fragment> SendFragmentAsync(long offset, ChunkAligner.Chunk chunk, CancellationToken ct)
    {
        var end = offset + chunk.Length - 1;

        var content = new StreamContent(chunk.Body);
        content.Headers.ContentLength = chunk.Length;

        // The total, on every fragment: Graph requires it, which is also why an upload that cannot declare
        // one never reaches this adapter. It is what lets the LAST fragment finish the object.
        content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {Text(offset)}-{Text(end)}/{Text(_total)}");

        using var request = new HttpRequestMessage(HttpMethod.Put, _url) { Content = content };

        return await _pipeline.ExecuteAsync(
            async token =>
            {
                using var message = await Send(request, carriesCallerBody: true, token).ConfigureAwait(false);

                // The send's own gate (attempt-bound, or response-wait-bound for this body-carrying PUT) is
                // gone the moment headers arrive; the read that follows opens a fresh one on the same clock.
                using var read = TimedGate.Armed(_client.Time, _client.AttemptTimeout, token);

                if (message.StatusCode == HttpStatusCode.Accepted)
                {
                    var body = await message.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);
                    return new Fragment(Expect(body, end + 1), null);
                }

                // 200/201 with a driveItem: this fragment carried the object's last byte, so Graph finished
                // it here. The item is adopted — the upload URL is spent from now on.
                if (message.IsSuccessStatusCode)
                {
                    var answer = await message.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);
                    return new Fragment(end + 1, Adopted(answer, WriteOperation));
                }

                // 416: the range is behind what Graph already holds — the crash window seen from the other
                // side. Nothing here can fix it and nothing here should try: the part fails, and the rewind
                // on the next resume reconciles the boundary.
                throw message.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    ? new StorageException(Provider, $"{WriteOperation} failed: the provider already holds these bytes.")
                    : await OneDriveErrors.FromSessionResponseAsync(message, WriteOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
            },
            retry: false,
            WriteOperation,
            ct).ConfigureAwait(false);
    }

    /// <summary>One request to the upload URL, over the RAW client. The URL is pre-authenticated and IS the
    /// credential: Graph refuses a request to it that also carries a bearer token.
    ///
    /// <para><paramref name="carriesCallerBody"/> is true only for a fragment, whose body is the caller's
    /// stream: it is bounded by the caller's token alone while it streams, and by
    /// <see cref="OneDriveResilienceOptions.ResponseWaitTimeout"/> once every byte of it is on the wire. The
    /// bodiless probe and abort pass false and run under the ordinary attempt timeout. The completing PUT
    /// does not come through here at all: it goes through
    /// <see cref="OneDriveClient.SendRawCompletionAsync"/>, under its own longer bound. Fetched under
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> in every case — never
    /// <c>ResponseContentRead</c>, which would buffer a failure body in full before anything here ever reads
    /// it (up to <c>MaxResponseContentBufferSize</c>, 2 GiB by default), defeating
    /// <see cref="OneDriveErrors.ReadBoundedStringAsync"/>'s cap entirely.</para></summary>
    private Task<HttpResponseMessage> Send(HttpRequestMessage request, bool carriesCallerBody, CancellationToken ct) =>
        _client.SendRawAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded: !carriesCallerBody, ct);

    /// <summary>The byte Graph says it wants next, checked against the one this fragment just filled. A
    /// different answer means the session and the provider disagree about where the object ends, which is
    /// never something to paper over; an answer carrying no range at all is nothing to check.</summary>
    private long Expect(string? body, long filled)
    {
        var next = string.IsNullOrWhiteSpace(body) ? null : GraphJson.ReadNextExpectedStart(body, WriteOperation);

        return next is null || next == filled
            ? filled
            : throw new StorageUnavailableException(
                Provider,
                $"{WriteOperation} failed: the provider expects byte {Text(next.Value)}, not the {Text(filled)} the fragment filled.");
    }

    private void EnsureOpen()
    {
        if (_finished)
        {
            throw new StorageException(Provider, "upload session is already completed or aborted.");
        }
    }

    /// <summary>What one fragment's answer said: where the object stands, and the driveItem when that
    /// fragment finished it.</summary>
    private sealed record Fragment(long Sent, JsonNode? Item);

    /// <summary>What <c>uploads.provider_session_json</c> holds. <c>tail</c> is base64 and always under one
    /// <c>FragmentAlignment</c>; <c>skip</c> is the crash-window reconciliation of <see cref="RewindAsync"/>;
    /// <c>item</c> is the driveItem a fragment already handed back, which no later request could ask
    /// for again.</summary>
    internal sealed record SessionState(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("sent")] long Sent,
        [property: JsonPropertyName("tail")] string? Tail,
        [property: JsonPropertyName("total")] long Total,
        [property: JsonPropertyName("contentType")] string? ContentType,
        [property: JsonPropertyName("mtime")] string? Mtime,
        [property: JsonPropertyName("nextPart")] int NextPart,
        [property: JsonPropertyName("skip")] long Skip,
        [property: JsonPropertyName("item")] JsonNode? Item);
}
