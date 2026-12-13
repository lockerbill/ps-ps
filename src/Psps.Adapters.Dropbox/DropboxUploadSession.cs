using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Uploads;

namespace Psps.Adapters.Dropbox;

/// <summary>One Dropbox upload session in progress (DS §6.2, §7.5): <c>files/upload_session/start</c>, then
/// strictly sequential <c>append_v2</c>s each naming the offset it continues from, then <c>finish</c> with the
/// commit. Dropbox itself is the authority on how many bytes the session holds — an append at the wrong
/// offset is refused with <c>incorrect_offset</c> and the <c>correct_offset</c> — which is what lets
/// <see cref="RewindAsync"/> close ADR-0017's crash window rather than fail on it.
///
/// <para>No alignment: Dropbox accepts an append of any size up to <see cref="DropboxLimits.AppendMax"/>, so
/// nothing is ever carried between parts. A part is cut by <see cref="ChunkAligner"/> with an alignment of one
/// byte purely for its forward-only windows onto the caller's stream and its skip handling — the chunks are
/// never buffered, and the "tail" is always empty.</para>
///
/// <para>No declared total is needed (no <see cref="AdapterCapabilities.RequiresUploadLength"/>): an S3
/// multipart upload of unknown size can use this session. When a total WAS declared it is enforced — no
/// part may pass it, and a completion short of it is refused.</para>
///
/// <para>The optional <see cref="DropboxContentHash"/> exists only for <see cref="DropboxAdapter.PutAsync"/>'s
/// single-caller use: a session Core drives spans restarts, and an in-memory hash it cannot serialise would
/// be wrong. Core's session is checked at finish for its size and for the presence of a content hash; Core
/// verifies its own SHA-256 of the bytes, and scrub compares the recorded content hash later (ADR-0016).</para></summary>
internal sealed partial class DropboxUploadSession : IUploadSession
{
    private const int StateVersion = 1;

    private const string Provider = DropboxErrors.Provider;

    private const string BeginOperation = "begin upload session";
    private const string WriteOperation = "write part";
    private const string ProbeOperation = "probe upload session";
    private const string CompleteOperation = "complete upload session";

    private readonly DropboxClient _client;
    private readonly DropboxPipeline _pipeline;
    private readonly DropboxLimits _limits;
    private readonly TimeProvider _time;
    private readonly int _maxErrorBodyBytes;
    private readonly string _sessionId;

    /// <summary>The Dropbox API path the commit writes to — validated on resume to lie inside this partition's
    /// root, so a tampered row can never commit an object somewhere the partition does not own.</summary>
    private readonly string _path;
    private readonly string? _mtime;
    private readonly long? _total;
    private readonly DropboxContentHash? _hasher;

    /// <summary>Bytes Dropbox holds for this session — the cursor offset the next append names.</summary>
    private long _offset;

    /// <summary>Bytes Dropbox holds that the index never recorded (ADR-0017): the re-sent part's first
    /// <c>_skip</c> bytes are read from the caller and dropped instead of being appended twice.</summary>
    private long _skip;
    private int _nextPart;
    private bool _finished;

    private DropboxUploadSession(
        DropboxClient client,
        DropboxPipeline pipeline,
        DropboxLimits limits,
        TimeProvider time,
        int maxErrorBodyBytes,
        SessionState state,
        DropboxContentHash? hasher)
    {
        _client = client;
        _pipeline = pipeline;
        _limits = limits;
        _time = time;
        _maxErrorBodyBytes = maxErrorBodyBytes;
        _sessionId = state.SessionId!;
        _path = state.Path!;
        _mtime = state.Mtime;
        _total = state.Total;
        _offset = state.Offset;
        _skip = state.Skip;
        _nextPart = state.NextPart;
        _hasher = hasher;
    }

    /// <summary>What Core has handed over and had hashed: everything Dropbox holds, minus the bytes it took
    /// that the index never recorded (see <see cref="RewindAsync"/>).</summary>
    public long BytesAccepted => _offset - _skip;

    public int NextPartNumber => _nextPart;

    /// <summary>False: an upload session is one append-only byte stream, and Core forwards in order for every
    /// adapter anyway (DS §6.2).</summary>
    public bool SupportsUnorderedParts => false;

    /// <summary>Opens the session: <c>upload_session/start {close:false}</c> with an EMPTY body. The answer's
    /// <c>session_id</c> is all that identifies the upload from then on.
    ///
    /// <para>Retried, although a start is not idempotent: a repeat after a lost answer opens a second
    /// session and the first is never used — Dropbox expires an idle session after 48 hours, so the cost of
    /// a retry is an orphan nobody pays for, while not retrying would fail an upload over one blip.</para></summary>
    public static async Task<DropboxUploadSession> BeginAsync(
        DropboxClient client,
        DropboxPipeline pipeline,
        DropboxLimits limits,
        TimeProvider time,
        string apiPath,
        long? totalLength,
        PutOptions options,
        DropboxContentHash? hasher,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(options);

        var argument = new JsonObject { ["close"] = false };

        var sessionId = await pipeline.ExecuteAsync(
            async token =>
            {
                // An empty body is rebuilt for a replay, so this is replayable — and therefore under the
                // attempt timeout like any other call without a caller body.
                using var response = await client.SendAsync(
                    () => DropboxClient.UploadRequest("files/upload_session/start", argument, new MemoryStream([]), 0),
                    replayable: true,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                using var read = TimedGate.Armed(client.Time, client.AttemptTimeout, token);

                if (!response.IsSuccessStatusCode)
                {
                    throw await DropboxErrors.FromResponseAsync(response, BeginOperation, client.Time, maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                }

                return ReadSessionId(await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false));
            },
            retry: true,
            BeginOperation,
            ct).ConfigureAwait(false);

        var state = new SessionState(
            StateVersion,
            sessionId,
            apiPath,
            Offset: 0,
            totalLength,
            options.Mtime is { } mtime ? DropboxAdapter.Timestamp(mtime) : null,
            NextPart: 1,
            Skip: 0);

        return new DropboxUploadSession(client, pipeline, limits, time, maxErrorBodyBytes, state, hasher);
    }

    /// <summary>Rehydrates a session from <c>uploads.provider_session_json</c>, validating it strictly and
    /// sending nothing: whether Dropbox still knows the session is exactly what the
    /// <see cref="RewindAsync"/> Core calls next asks.</summary>
    public static DropboxUploadSession Resume(
        DropboxClient client,
        DropboxPipeline pipeline,
        DropboxLimits limits,
        TimeProvider time,
        string root,
        string serializedState,
        int maxErrorBodyBytes = DropboxResilienceOptions.DefaultMaxErrorBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(root);

        var state = ParseState(serializedState, root);
        return new DropboxUploadSession(client, pipeline, limits, time, maxErrorBodyBytes, state, hasher: null);
    }

    /// <summary>Forwards one part as sequential appends of at most <see cref="DropboxLimits.AppendMax"/>, each
    /// a window onto the caller's stream. Nothing about the session moves until every append has been
    /// acknowledged and the stream read to its end: a part that fails leaves the session exactly where it was,
    /// and Core re-sends the same part after the rewind on its next resume reconciles whatever did land.
    ///
    /// <para>An <c>incorrect_offset</c> on a DATA append is not guessed at — it means this session and Dropbox
    /// disagree about the boundary, and only the rewind, which starts from what the index recorded, may
    /// decide what to do about that. It fails the part as a plain <see cref="StorageException"/>.</para></summary>
    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        EnsureOpen();

        if (partNumber != _nextPart)
        {
            throw new StorageException(Provider, $"expected part {Text(_nextPart)} but got {Text(partNumber)}.");
        }

        if (_skip > length)
        {
            throw new StorageException(
                Provider,
                $"part {Text(partNumber)} is {Text(length)} bytes, too short to re-send the {Text(_skip)} the provider already holds.");
        }

        if (_total is { } total && BytesAccepted + length > total)
        {
            throw new StorageException(
                Provider,
                $"part {Text(partNumber)} would take the upload past its declared size of {Text(total)} bytes.");
        }

        var body = new DropboxBodyStream(content, length, _hasher);
        var aligner = new ChunkAligner(ReadOnlyMemory<byte>.Empty, body, length, _skip, alignment: 1, _limits.AppendMax);
        var offset = _offset;

        try
        {
            // Bytes Dropbox already holds: read from the caller so Core's hashing stream still sees them
            // (DS §6.2), then dropped instead of being appended twice.
            await aligner.SkipAsync(ct).ConfigureAwait(false);

            while (aligner.NextChunk() is { } chunk)
            {
                await AppendAsync(offset, chunk.Body, chunk.Length, ct).ConfigureAwait(false);
                offset += chunk.Length;
            }

            await aligner.FinishAsync(ct).ConfigureAwait(false);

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

        _offset = offset;
        _skip = 0;
        _nextPart = partNumber + 1;
        return new PartResult(partNumber, length, null);
    }

    /// <summary>Only meaningful while the session is open: after a finish or an abort there is no provider
    /// session left for the returned JSON to point at.</summary>
    public string Serialize()
    {
        EnsureOpen();

        return JsonSerializer.Serialize(new SessionState(
            StateVersion,
            _sessionId,
            _path,
            _offset,
            _total,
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

    private static string ReadSessionId(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new StorageException(Provider, $"{BeginOperation} failed: the provider returned an empty response.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("session_id", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 } sessionId
                ? sessionId
                : throw new StorageException(Provider, $"{BeginOperation} failed: the provider named no upload session.");
        }
        catch (JsonException ex)
        {
            throw DropboxErrors.Map(ex, BeginOperation);
        }
    }

    private static SessionState ParseState(string serialized, string root)
    {
        SessionState? state;
        try
        {
            state = JsonSerializer.Deserialize<SessionState>(serialized);
        }
        catch (JsonException ex)
        {
            throw Invalid(ex);
        }

        if (state is null || state.V != StateVersion || state.SessionId is not { Length: > 0 } || state.Path is not { Length: > 1 } path
            || !path.StartsWith('/') || state.Offset < 0 || state.Skip < 0 || state.Skip > state.Offset || state.NextPart < 1
            || state.Total is < 0 || (state.Total is { } total && state.Offset - state.Skip > total))
        {
            throw Invalid(null);
        }

        // The commit path must name an object INSIDE this partition's root — never the root itself, never
        // anywhere else in the account, never through a dot segment — and it must be a Core session
        // temporary. Every session Core opens is (UploadPreparer, BlobMigrator: `.psps-upload-<ulid>-<name>`);
        // the one caller that is not, an index snapshot over the single-request limit, goes through
        // DropboxAdapter.PutAsync's own session, which never serialises and never comes back through here.
        // So the check belongs to RESUME only, and a fresh begin is not held to it.
        try
        {
            var relative = DropboxPaths.FromApiPath(root, path);
            if (relative.IsRoot || !relative.Name.StartsWith(UploadNames.TempPrefix, StringComparison.Ordinal))
            {
                throw Invalid(null);
            }
        }
        catch (StorageException ex) when (ex.Message != InvalidMessage)
        {
            throw Invalid(ex);
        }

        return state;
    }

    private const string InvalidMessage = "invalid upload session state.";

    private static StorageException Invalid(Exception? inner) => new(Provider, InvalidMessage, inner: inner);

    /// <summary>One data append. The body is the caller's forward-only stream, so it is neither retried nor
    /// replayed on a 401, and it is NOT under the attempt timeout (<c>replayable: false</c>): moving it may
    /// take as long as the line needs.</summary>
    private async Task AppendAsync(long offset, Stream chunk, long length, CancellationToken ct)
    {
        var argument = Cursor(offset);
        argument["close"] = false;

        await _pipeline.ExecuteAsync(
            async token =>
            {
                using var response = await _client.SendAsync(
                    () => DropboxClient.UploadRequest("files/upload_session/append_v2", argument, chunk, length),
                    replayable: false,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    using var read = TimedGate.Armed(_client.Time, _client.AttemptTimeout, token);
                    throw DropboxErrors.ForSession(
                        await DropboxErrors.FromResponseAsync(response, WriteOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false),
                        WriteOperation);
                }

                return true;
            },
            retry: false,
            WriteOperation,
            ct).ConfigureAwait(false);
    }

    private JsonObject Cursor(long offset) => new()
    {
        ["cursor"] = new JsonObject { ["session_id"] = _sessionId, ["offset"] = offset },
    };

    private void EnsureOpen()
    {
        if (_finished)
        {
            throw new StorageException(Provider, "upload session is already completed or aborted.");
        }
    }

    /// <summary>What <c>uploads.provider_session_json</c> holds. <c>offset</c> is what Dropbox holds;
    /// <c>skip</c> is the crash-window reconciliation of <see cref="RewindAsync"/>; <c>total</c> is null for
    /// an upload of unknown size.</summary>
    internal sealed record SessionState(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("sessionId")] string? SessionId,
        [property: JsonPropertyName("path")] string? Path,
        [property: JsonPropertyName("offset")] long Offset,
        [property: JsonPropertyName("total")] long? Total,
        [property: JsonPropertyName("mtime")] string? Mtime,
        [property: JsonPropertyName("nextPart")] int NextPart,
        [property: JsonPropertyName("skip")] long Skip);
}
