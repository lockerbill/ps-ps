using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.S3;
using Amazon.S3.Model;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;

namespace Psps.Adapters.S3;

/// <summary>An S3 multipart upload in progress (DS §6.2, §7.2). The recorded part list is the whole truth:
/// a part that reached S3 but was not recorded is simply re-uploaded under the same part number and S3
/// overwrites it, which is why S3 has no ADR-0017 crash window and <see cref="RewindAsync"/> needs no
/// network call.
///
/// <para>Parts are forwarded and hashed strictly in order: each part's bytes go straight to
/// <c>UploadPart</c> while feeding a per-part MD5 (checked against the part's ETag) and the whole-object
/// MD5 whose state is exported into <see cref="Serialize"/>, so a resumed session finishes with the correct
/// digest without ever re-reading the object.</para></summary>
internal sealed class S3UploadSession : IUploadSession
{
    private const int StateVersion = 1;
    private const string Provider = "s3";

    private readonly IAmazonS3 _client;
    private readonly S3Pipeline _pipeline;
    private readonly S3Limits _limits;
    private readonly string _bucket;
    private readonly string _key;
    private readonly string _uploadId;
    private readonly string? _contentType;
    private readonly long? _totalLength;
    private readonly List<PartState> _parts;

    /// <summary>The running MD5's exported state at every part boundary this session has reached — the
    /// position it started from, plus one per part it has written since. That is what makes
    /// <see cref="RewindAsync"/> able to actually drop a part: MD5 cannot be run backwards, so a position
    /// with no snapshot is unreachable. In memory only, and deliberately so: see
    /// <see cref="RewindAsync"/>.</summary>
    private readonly Dictionary<long, byte[]> _md5AtBoundary = [];

    /// <summary>The byte position a resumed session was rehydrated at, or null for a session that began
    /// here. Only used to explain a refused rewind: a resumed session's earliest snapshot is this position,
    /// so anything behind it is unreachable for a reason worth naming.</summary>
    private readonly long? _resumedAt;

    private IncrementalMd5 _md5;
    private long _md5Position;
    private bool _finished;

    private S3UploadSession(
        IAmazonS3 client,
        S3Pipeline pipeline,
        S3Limits limits,
        string bucket,
        string key,
        string uploadId,
        string? contentType,
        long? totalLength,
        List<PartState> parts,
        IncrementalMd5 md5,
        bool resumed)
    {
        _client = client;
        _pipeline = pipeline;
        _limits = limits;
        _bucket = bucket;
        _key = key;
        _uploadId = uploadId;
        _contentType = contentType;
        _totalLength = totalLength;
        _parts = parts;
        _md5 = md5;
        BytesAccepted = parts.Sum(p => p.Size);
        NextPartNumber = parts.Count + 1;
        _md5Position = BytesAccepted;
        _md5AtBoundary[BytesAccepted] = md5.Export();
        _resumedAt = resumed ? BytesAccepted : null;
    }

    public long BytesAccepted { get; private set; }

    public int NextPartNumber { get; private set; }

    /// <summary>False even though S3 itself accepts parts in any order: the running whole-object MD5 this
    /// session keeps (DS §6.2) is only defined for parts forwarded in order, so Core's part buffer
    /// (ADR-0014) hands them over in order and this session enforces it.</summary>
    public bool SupportsUnorderedParts => false;

    public static async Task<S3UploadSession> BeginAsync(
        IAmazonS3 client,
        S3Pipeline pipeline,
        S3Limits limits,
        string bucket,
        string key,
        long? totalLength,
        PutOptions options,
        string? storageClass,
        CancellationToken ct)
    {
        var request = new InitiateMultipartUploadRequest
        {
            BucketName = bucket,
            Key = key,
            ContentType = options.ContentType,
        };

        request.StorageClass = S3Adapter.ToStorageClass(storageClass);
        S3Adapter.ApplyUserMeta(request.Metadata, options.UserMeta);

        var response = await pipeline
            .ExecuteAsync(token => client.InitiateMultipartUploadAsync(request, token), retry: true, "initiate multipart upload", ct)
            .ConfigureAwait(false);

        return new S3UploadSession(client, pipeline, limits, bucket, key, response.UploadId, options.ContentType, totalLength, [], new IncrementalMd5(), resumed: false);
    }

    public static async Task<S3UploadSession> ResumeAsync(
        IAmazonS3 client,
        S3Pipeline pipeline,
        S3Limits limits,
        string bucket,
        string serializedState,
        CancellationToken ct)
    {
        var state = ParseState(serializedState);

        var parts = state.Parts!
            .Select(p => new PartState(p.N, p.ETag!, p.Size))
            .ToList();

        IncrementalMd5 md5;
        try
        {
            md5 = IncrementalMd5.Import(Convert.FromBase64String(state.Md5!));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new StorageException(Provider, "invalid upload session state.", inner: ex);
        }

        if (parts.Sum(p => p.Size) != state.Bytes || state.NextPart != parts.Count + 1)
        {
            throw new StorageException(Provider, "upload state does not match the provider");
        }

        // Proves the upload id is still open at the provider. A gone upload maps to
        // StorageNotFoundException, which Core treats as an abandoned session rather than corruption.
        await pipeline.ExecuteAsync(
            token => client.ListPartsAsync(new ListPartsRequest { BucketName = bucket, Key = state.Key!, UploadId = state.UploadId! }, token),
            retry: true,
            "list multipart parts",
            ct).ConfigureAwait(false);

        return new S3UploadSession(client, pipeline, limits, bucket, state.Key!, state.UploadId!, state.ContentType, null, parts, md5, resumed: true);
    }

    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureOpen();

        if (partNumber != NextPartNumber)
        {
            throw new StorageException(Provider, $"expected part {NextPartNumber} but got {partNumber}.");
        }

        // S3 only reports a too-small non-final part at CompleteMultipartUpload, with the whole upload
        // already lost, so a misconfigured part size is caught here instead — on part 1, which is the part
        // that reveals it, and only for an upload big enough to have a legal split at all. A later short
        // part is not a configuration error (a caller may resend one, and the last part has no minimum);
        // S3 keeps the final word on those.
        if (partNumber == 1 && _totalLength is { } total && total > _limits.MinPartSize &&
            length < _limits.MinPartSize && length < total)
        {
            throw new StorageException(
                Provider,
                "multipart parts other than the last must be at least 5 MiB; raise upload.partSize");
        }

        var partMd5 = new IncrementalMd5();
        var objectMd5 = _md5.Clone();
        var body = new S3BodyStream(content, length, partMd5, objectMd5, declareSeekable: true);

        var request = new UploadPartRequest
        {
            BucketName = _bucket,
            Key = _key,
            UploadId = _uploadId,
            PartNumber = partNumber,
            InputStream = body,
            PartSize = length,
            DisableDefaultChecksumValidation = true,
        };

        UploadPartResponse response;
        try
        {
            response = await _pipeline
                .ExecuteAsync(token => _client.UploadPartAsync(request, token), retry: false, "upload part", ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "part");
        }

        if (body.BytesRead != length)
        {
            throw new StorageException(Provider, $"part length mismatch: expected {length} got {body.BytesRead}.");
        }

        await body.DrainAsync("part", ct).ConfigureAwait(false);

        var etag = Unquote(response.ETag);
        var expected = Convert.ToHexStringLower(partMd5.Finish());
        if (IsMd5Hex(etag) && !string.Equals(etag, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, "part ETag does not match the uploaded content.");
        }

        _parts.Add(new PartState(partNumber, etag, length));
        _md5 = objectMd5;
        _md5Position += length;
        BytesAccepted += length;
        NextPartNumber = partNumber + 1;
        _md5AtBoundary[BytesAccepted] = _md5.Export();
        return new PartResult(partNumber, length, etag);
    }

    /// <summary>Drops the recorded parts beyond <paramref name="bytesAccepted"/> so the session continues
    /// from the index's position (ADR-0017). No network call: the dropped part numbers are simply
    /// re-uploaded and S3 replaces them at <see cref="CompleteAsync"/>, which names only the recorded parts.
    /// The running MD5 is rolled back to the boundary's snapshot, so the completed object's digest is over
    /// the bytes that survive the rewind rather than the ones that were discarded.
    ///
    /// <para>Two positions are refused as corruption: one that is not the sum of a prefix of the recorded
    /// parts (unreachable on S3, where a part is the smallest unit that exists), and one this session holds
    /// no MD5 snapshot for — MD5 does not run backwards, so a position the running hash has never stood at
    /// cannot be resumed from without re-reading the object.</para>
    ///
    /// <para><b>A resumed session therefore only accepts its serialised position</b> (or a boundary it has
    /// written since): the state JSON carries one MD5 export, the one at <c>bytes</c>, and the per-boundary
    /// exports are held in memory only. That narrowing is deliberate, not an omission. Core writes
    /// <c>provider_session_json</c>, <c>bytes_received</c> and <c>next_part</c> in one transaction and calls
    /// <see cref="RewindAsync"/> with that row's values immediately after
    /// <see cref="IStorageAdapter.ResumeUploadAsync"/>, so on S3 the requested position is always the
    /// serialised one and the rewind is the idempotent no-op (DS §6.2). Serialising an MD5 export per part
    /// would add ~120 bytes per part to every session row to reach a case S3 cannot produce: unlike LocalFs,
    /// an S3 part that was forwarded but not recorded is simply overwritten by its re-send, so the recorded
    /// state is never ahead of the index.</para></summary>
    public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesAccepted);
        EnsureOpen();
        ct.ThrowIfCancellationRequested();

        var keep = -1;
        long sum = 0;
        if (bytesAccepted == 0)
        {
            keep = 0;
        }

        for (var i = 0; i < _parts.Count && keep < 0; i++)
        {
            sum += _parts[i].Size;
            if (sum == bytesAccepted)
            {
                keep = i + 1;
            }
        }

        if (keep < 0)
        {
            throw new StorageException(Provider, "upload state is not on a recorded part boundary");
        }

        if (bytesAccepted != _md5Position)
        {
            if (!_md5AtBoundary.TryGetValue(bytesAccepted, out var snapshot))
            {
                throw new StorageException(
                    Provider,
                    _resumedAt is { } resumedAt
                        ? $"a resumed upload can only rewind to its serialised position ({resumedAt} bytes) or to a part boundary written since; {bytesAccepted} is behind it"
                        : "upload state is ahead of the running hash");
            }

            _md5 = IncrementalMd5.Import(snapshot);
            _md5Position = bytesAccepted;
        }

        foreach (var stale in _md5AtBoundary.Keys.Where(position => position > bytesAccepted).ToList())
        {
            _md5AtBoundary.Remove(stale);
        }

        _parts.RemoveRange(keep, _parts.Count - keep);
        BytesAccepted = bytesAccepted;
        NextPartNumber = nextPartNumber;
        return Task.CompletedTask;
    }

    public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();

        if (_parts.Count == 0)
        {
            throw new StorageException(Provider, "cannot complete an upload with no parts.");
        }

        var request = new CompleteMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = _key,
            UploadId = _uploadId,
            PartETags = [.. _parts.Select(p => new PartETag(p.N, p.ETag))],
        };

        var response = await _pipeline
            .ExecuteAsync(token => _client.CompleteMultipartUploadAsync(request, token), retry: true, "complete multipart upload", ct)
            .ConfigureAwait(false);

        _finished = true;

        var etag = Unquote(response.ETag);
        var composite = ComputeComposite();

        if (composite is not null && etag.Contains('-', StringComparison.Ordinal) &&
            !string.Equals(etag, composite, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, "object ETag does not match the uploaded parts.");
        }

        var md5Hex = Convert.ToHexStringLower(_md5.Finish());
        return new PutResult(
            S3Keys.ToRef(_key),
            BytesAccepted,
            md5Hex,
            Sha256: null,
            ProviderHash: composite,
            ETag: response.ETag,
            ProviderHashKind: composite is null ? null : "composite-etag");
    }

    public async Task AbortAsync(CancellationToken ct)
    {
        if (_finished)
        {
            return;
        }

        try
        {
            await _pipeline.ExecuteAsync(
                token => _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = _key, UploadId = _uploadId }, token),
                retry: true,
                "abort multipart upload",
                ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            // Already gone: aborting is idempotent.
        }

        // Only once the provider has actually dropped the upload. Marking the session finished first would
        // turn a transient abort failure into a silent leak: the multipart upload would stay open at the
        // provider (billed, and holding its parts) while every retry of the abort returned immediately.
        _finished = true;
    }

    /// <summary>Only meaningful while the session is open: after a complete or an abort there is no provider
    /// state left for the returned JSON to point at, and persisting it would give Core a session row it
    /// could later "resume" into an upload id the provider has already dropped.</summary>
    public string Serialize()
    {
        EnsureOpen();

        return JsonSerializer.Serialize(new SessionState(
            StateVersion,
            _key,
            _uploadId,
            BytesAccepted,
            NextPartNumber,
            [.. _parts.Select(p => new PartJson(p.N, p.ETag, p.Size))],
            Convert.ToBase64String(_md5.Export()),
            _contentType));
    }

    public ValueTask DisposeAsync()
    {
        // Deliberately does not abort: a disposed session may be resumed later from its serialised state.
        return ValueTask.CompletedTask;
    }

    internal static string Unquote(string? etag) => etag is null ? "" : etag.Trim('"');

    internal static bool IsMd5Hex(string value) =>
        value.Length == 32 && value.All(c => char.IsAsciiDigit(c) || (char.ToLowerInvariant(c) is >= 'a' and <= 'f'));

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

        if (state is null || state.V != StateVersion || string.IsNullOrEmpty(state.Key) ||
            string.IsNullOrEmpty(state.UploadId) || string.IsNullOrEmpty(state.Md5) || state.Parts is null ||
            state.Parts.Any(p => string.IsNullOrEmpty(p.ETag)))
        {
            throw new StorageException(Provider, "invalid upload session state.");
        }

        return state;
    }

    private string? ComputeComposite()
    {
        var digests = new List<byte[]>(_parts.Count);
        foreach (var part in _parts)
        {
            if (!IsMd5Hex(part.ETag))
            {
                return null; // e.g. SSE-KMS: the part ETag is not an MD5, so no composite can be derived.
            }

            digests.Add(Convert.FromHexString(part.ETag));
        }

        return CompositeETag.Compute(digests);
    }

    private void EnsureOpen()
    {
        if (_finished)
        {
            throw new StorageException(Provider, "upload session is already completed or aborted.");
        }
    }

    private sealed record PartState(int N, string ETag, long Size);

    internal sealed record PartJson(
        [property: JsonPropertyName("n")] int N,
        [property: JsonPropertyName("etag")] string? ETag,
        [property: JsonPropertyName("size")] long Size);

    internal sealed record SessionState(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("uploadId")] string? UploadId,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("nextPart")] int NextPart,
        [property: JsonPropertyName("parts")] IReadOnlyList<PartJson>? Parts,
        [property: JsonPropertyName("md5")] string? Md5,
        [property: JsonPropertyName("contentType")] string? ContentType);
}
