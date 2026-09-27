using Amazon.S3;
using Amazon.S3.Model;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using CoreByteRange = Psps.Core.Abstractions.Storage.ByteRange;
using S3ByteRange = Amazon.S3.Model.ByteRange;

namespace Psps.Adapters.S3;

/// <summary>Storage adapter over an S3-compatible bucket (DS §7.2). Objects are stored as-is under the
/// key prefix <c>&lt;root&gt;/</c>, mirroring the virtual tree (ADR-0002), so the bucket stays readable with
/// any other S3 tool.
///
/// <para>Nothing is ever buffered: uploads stream the caller's forward-only content straight into
/// <c>PutObject</c>/<c>UploadPart</c> (see <see cref="S3BodyStream"/>), which is also why the SDK's own
/// retries are disabled and the Polly pipeline only retries requests without a body (DS §5.3).</para></summary>
internal sealed partial class S3Adapter : IStorageAdapter
{
    private const string Provider = "s3";

    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    private readonly string _rootPrefix;
    private readonly long _capacityBytes;
    private readonly string? _storageClass;
    private readonly S3Limits _limits;
    private readonly S3Pipeline _pipeline;

    public S3Adapter(
        IAmazonS3 client,
        string bucket,
        string rootPrefix,
        long capacityBytes,
        string? storageClass,
        S3Limits limits,
        S3ResilienceOptions resilience)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(rootPrefix);
        ArgumentNullException.ThrowIfNull(limits);

        _client = client;
        _bucket = bucket;
        // Exactly one trailing slash, whatever the caller passed: "ps-ps", "ps-ps/" and "ps-ps//" are the
        // same root, and a doubled slash would produce the key "ps-ps//vol/a.bin" — a real, different object
        // that no other S3 tool would show under the folder the user expects (ADR-0002).
        _rootPrefix = rootPrefix.TrimEnd('/') + "/";
        _capacityBytes = capacityBytes;
        _storageClass = storageClass;
        _limits = limits;
        _pipeline = new S3Pipeline(resilience);
    }

    /// <summary>No <see cref="AdapterCapabilities.ReportsQuota"/> (a bucket has no quota — capacity is
    /// configured) and no <see cref="AdapterCapabilities.PreservesMtime"/> (S3 owns <c>LastModified</c>).
    /// Keys are byte strings, so the store is case-sensitive.
    ///
    /// <para>No <see cref="AdapterCapabilities.UnorderedParts"/> either, even though S3 multipart genuinely
    /// accepts parts in any order: Core's part buffer reorders for every adapter (ADR-0014) and the running
    /// whole-object MD5 of DS §6.2 is only defined in order, so the session's
    /// <c>SupportsUnorderedParts => false</c> is the authoritative answer. Advertising the flag here would
    /// contradict it and invite a caller to skip the buffer.</para></summary>
    public AdapterCapabilities Capabilities =>
        AdapterCapabilities.ServerSideMove
        | AdapterCapabilities.ServerSideCopy
        | AdapterCapabilities.RangeRead
        | AdapterCapabilities.ProviderMd5
        | AdapterCapabilities.CaseSensitive
        | AdapterCapabilities.AtomicEmptyFolderDelete;

    /// <summary>One <c>ListObjectsV2</c> under the root prefix (plan ruling): it proves credentials,
    /// endpoint, bucket and the list permission the adapter needs anyway, and unlike <c>HeadBucket</c> it
    /// behaves the same on every S3-compatible target. Never throws — health is a report, not a failure.
    ///
    /// <para>The probe runs with <c>retry: false</c>. A health check is a cadence-driven sample, not a
    /// request a user is waiting on: against a dead endpoint the retry ladder's backoff dominates the whole
    /// check by an order of magnitude, which makes <c>partition add</c> crawl and pushes the check towards
    /// <c>HealthService</c>'s own timeout, while telling us nothing the next sample would not. Three
    /// consecutive failed samples are what marks a partition unreachable (FS §4.3), so a single blip is
    /// already tolerated at that level. The circuit breaker still observes the probe, so a bucket that is
    /// failing everything keeps its circuit open.</para>
    ///
    /// <para>An outage is a report, but a refused CREDENTIAL is thrown — the same policy as the Drive probe
    /// (DS §7.2, §7.3). The distinction is <c>HealthService</c>'s, not this adapter's: a returned
    /// <c>HealthResult(Ok: false)</c> is counted with <c>authFailure: false</c> and needs three consecutive
    /// samples to mark the partition unreachable, while a THROWN <see cref="StorageAuthException"/> records
    /// <c>authFailure: true</c> and flips it on the first failed sweep (FS §4.3). Revoked or rotated keys are
    /// exactly that case: no further sample can fix them, and the user has to supply new ones. Flattening
    /// them into a report would keep the partition retrying a credential that will never work again.</para></summary>
    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            await _pipeline.ExecuteAsync(
                token => _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = _rootPrefix, MaxKeys = 1 }, token),
                retry: false,
                "check health",
                ct).ConfigureAwait(false);

            return new HealthResult(true, null, new QuotaInfo(_capacityBytes, null));
        }
        catch (StorageAuthException)
        {
            throw;
        }
        catch (StorageException ex)
        {
            return new HealthResult(false, ex.Message, null);
        }
    }

    /// <summary>Capacity comes from config: buckets report neither capacity nor usage, and Core's own
    /// <c>partitions.used_bytes</c> is the authority on what has been stored (DS §7.2).</summary>
    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new QuotaInfo(_capacityBytes, null));
    }

    /// <summary>A <c>HeadObject</c>, and — when there is no object at the key — one single-key list under
    /// <c>key + "/"</c>, which is how a "folder" exists on S3: as a prefix that something lives under, or as
    /// the empty marker object <see cref="EnsureFolderAsync"/> writes (ADR-0018).</summary>
    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            return new ObjectInfo(path, S3Keys.ToRef(_rootPrefix), true, 0, null, null, null, null, null);
        }

        var key = Key(path);

        try
        {
            var head = await _pipeline.ExecuteAsync(
                token => _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = key }, token),
                retry: true,
                "stat object",
                ct).ConfigureAwait(false);

            var etag = S3UploadSession.Unquote(head.ETag);
            var (providerHash, kind) = ClassifyETag(etag);

            return new ObjectInfo(
                path,
                S3Keys.ToRef(key),
                IsFolder: false,
                head.ContentLength,
                ToUtc(head.LastModified),
                Md5: kind == "md5" ? etag : null,
                Sha256: null,
                ProviderHash: providerHash,
                ETag: head.ETag,
                ProviderHashKind: kind);
        }
        catch (StorageNotFoundException)
        {
            return await StatFolderAsync(path, key, ct).ConfigureAwait(false);
        }
    }

    public async Task<Stream> OpenReadAsync(ProviderRef @ref, CoreByteRange? range, CancellationToken ct)
    {
        var key = S3Keys.FromRef(@ref);
        var request = new GetObjectRequest { BucketName = _bucket, Key = key };

        if (range is { } r)
        {
            request.ByteRange = new S3ByteRange($"bytes={r.Start}-{(r.End?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)}");
        }

        var response = await _pipeline
            .ExecuteAsync(token => _client.GetObjectAsync(request, token), retry: true, "open object", ct)
            .ConfigureAwait(false);

        return new S3ResponseStream(response);
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        var key = Key(path);

        if (length > _limits.SingleRequestMax)
        {
            return await PutMultipartAsync(key, content, length, options, ct).ConfigureAwait(false);
        }

        var md5 = new IncrementalMd5();
        var body = new S3BodyStream(content, length, objectMd5: md5);

        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            InputStream = body,
            ContentType = options.ContentType,
            StorageClass = ToStorageClass(_storageClass),

            // The body is the caller's forward-only stream: the SDK must neither rewind it before an
            // attempt nor dispose it afterwards (Core owns it well past this request), and its own
            // integrity hashing would have to buffer to compute a checksum up front.
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            DisableDefaultChecksumValidation = true,
        };

        request.Headers.ContentLength = length;
        ApplyUserMeta(request.Metadata, options.UserMeta);

        PutObjectResponse response;
        try
        {
            response = await _pipeline
                .ExecuteAsync(token => _client.PutObjectAsync(request, token), retry: false, "put object", ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "content");
        }

        if (body.BytesRead != length)
        {
            throw new StorageException(Provider, $"content length mismatch: expected {length} got {body.BytesRead}.");
        }

        await body.DrainAsync("content", ct).ConfigureAwait(false);

        var md5Hex = Convert.ToHexStringLower(md5.Finish());
        var etag = S3UploadSession.Unquote(response.ETag);

        if (!S3UploadSession.IsMd5Hex(etag))
        {
            // e.g. SSE-KMS: the ETag is not the object's MD5, so there is no provider hash to record
            // and — per ADR-0016 — no kind either.
            return new PutResult(S3Keys.ToRef(key), length, md5Hex, null, null, response.ETag, null);
        }

        if (!string.Equals(etag, md5Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, "object ETag does not match the uploaded content.");
        }

        return new PutResult(S3Keys.ToRef(key), length, md5Hex, null, md5Hex, response.ETag, "md5");
    }

    public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        return await S3UploadSession
            .BeginAsync(_client, _pipeline, _limits, _bucket, Key(path), totalLength, options, _storageClass, ct)
            .ConfigureAwait(false);
    }

    public async Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(serializedState);

        return await S3UploadSession
            .ResumeAsync(_client, _pipeline, _limits, _bucket, serializedState, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Idempotent: S3 answers a delete of a key that is not there with 204.</summary>
    public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        var key = S3Keys.FromRef(@ref);

        await _pipeline.ExecuteAsync(
            token => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, token),
            retry: true,
            "delete object",
            ct).ConfigureAwait(false);
    }

    /// <summary>Writes the empty marker object <c>&lt;key&gt;/</c> (ADR-0018). S3 has no folders, so without
    /// a marker an empty folder simply would not exist; with one, <c>PutObject</c>'s natural idempotence
    /// makes concurrent calls safe and the folder shows up in this adapter's listings, in a rescan and in
    /// the provider's own console.</summary>
    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return; // the root prefix needs no marker: StatAsync answers it as a folder unconditionally.
        }

        using var empty = new MemoryStream([]);
        var request = new PutObjectRequest
        {
            BucketName = _bucket,
            Key = FolderKey(folder),
            InputStream = empty,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            DisableDefaultChecksumValidation = true,
        };

        request.Headers.ContentLength = 0;

        await _pipeline
            .ExecuteAsync(token => _client.PutObjectAsync(request, token), retry: true, "create folder", ct)
            .ConfigureAwait(false);
    }

    /// <summary>Removes the folder's marker object when nothing else lives under the prefix. Never throws
    /// (DS §5.2): a folder that is not empty, or a provider hiccup, simply leaves the marker alone.</summary>
    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return;
        }

        var markerKey = FolderKey(folder);

        try
        {
            var listing = await _pipeline.ExecuteAsync(
                token => _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = markerKey, MaxKeys = 2 }, token),
                retry: true,
                "list folder",
                ct).ConfigureAwait(false);

            var keys = listing.S3Objects ?? [];
            if (keys.Any(o => !string.Equals(o.Key, markerKey, StringComparison.Ordinal)))
            {
                return; // not empty
            }

            if (keys.Count == 1)
            {
                await _pipeline.ExecuteAsync(
                    token => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = markerKey }, token),
                    retry: true,
                    "delete folder",
                    ct).ConfigureAwait(false);
            }
        }
        catch (StorageException)
        {
            // Best effort, per the contract: an empty-folder cleanup never fails a caller's operation.
        }
    }

    /// <summary>Gives back everything this adapter built: the SDK client AND the Polly pipeline, whose
    /// concurrency limiter is this partition's alone (carried from the M7 close-out — the pipeline used to be
    /// built per adapter and never released).</summary>
    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _pipeline.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static S3StorageClass? ToStorageClass(string? storageClass) =>
        string.IsNullOrEmpty(storageClass) ? null : S3StorageClass.FindValue(storageClass);

    internal static void ApplyUserMeta(MetadataCollection metadata, IReadOnlyDictionary<string, string>? userMeta)
    {
        if (userMeta is null)
        {
            return;
        }

        foreach (var (name, value) in userMeta)
        {
            metadata[name] = value; // the SDK adds the x-amz-meta- prefix when it is missing.
        }
    }

    /// <summary>An object's ETag is its MD5 for a single-request put, and the composite
    /// <c>&lt;hex&gt;-&lt;parts&gt;</c> for a multipart object; anything else (SSE-KMS, a foreign tool) is
    /// not a hash the scrub can use, so it is reported as no hash at all rather than a hash of unknown kind
    /// (ADR-0016).</summary>
    private static (string? ProviderHash, string? Kind) ClassifyETag(string etag)
    {
        if (S3UploadSession.IsMd5Hex(etag))
        {
            return (etag, "md5");
        }

        var dash = etag.IndexOf('-', StringComparison.Ordinal);
        if (dash == 32 && S3UploadSession.IsMd5Hex(etag[..dash]) && int.TryParse(etag[(dash + 1)..], out var parts) && parts > 0)
        {
            return (etag, "composite-etag");
        }

        return (null, null);
    }

    private static DateTimeOffset? ToUtc(DateTime? value) =>
        value is { } dt ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)) : null;

    private string Key(ProviderPath path) => S3Keys.ToKey(_rootPrefix, path);

    private string FolderKey(ProviderPath folder) => Key(folder) + "/";

    private async Task<ObjectInfo?> StatFolderAsync(ProviderPath path, string key, CancellationToken ct)
    {
        var prefix = key + "/";
        var listing = await _pipeline.ExecuteAsync(
            token => _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, MaxKeys = 1 }, token),
            retry: true,
            "stat folder",
            ct).ConfigureAwait(false);

        if ((listing.S3Objects?.Count ?? 0) == 0)
        {
            return null;
        }

        return new ObjectInfo(path, S3Keys.ToRef(prefix), IsFolder: true, 0, null, null, null, null, null);
    }

    /// <summary>Objects above the 5 GiB <c>PutObject</c> limit go up as an internal multipart upload
    /// (DS §7.2), still without buffering: each part is a bounded, non-seekable slice of the same caller
    /// stream.</summary>
    private async Task<PutResult> PutMultipartAsync(string key, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        var session = await S3UploadSession
            .BeginAsync(_client, _pipeline, _limits, _bucket, key, length, options, _storageClass, ct)
            .ConfigureAwait(false);

        try
        {
            var partNumber = 1;
            var remaining = length;

            while (remaining > 0)
            {
                var partSize = Math.Min(_limits.InternalPartSize, remaining);
                var slice = new S3BodyStream(content, partSize);
                await session.WritePartAsync(partNumber, slice, partSize, ct).ConfigureAwait(false);
                partNumber++;
                remaining -= partSize;
            }

            // Drained before the complete, not after: the zero-length read is where Core's hashing stream
            // finalises the blob hash and where a caller holding more than it declared gives itself away,
            // and that has to be known while the upload can still be aborted — otherwise the key would be
            // left holding a completed object the call reports as failed.
            await new S3BodyStream(content, 0).DrainAsync("content", ct).ConfigureAwait(false);

            return await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
        }
        catch
        {
            await AbortQuietlyAsync(session.AbortAsync).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Undoes a multipart upload that a failure left in progress, without ever standing in for the
    /// failure that caused it: the abort is best effort, runs on <see cref="CancellationToken.None"/> so a
    /// cancelled call still cleans up after itself, and a provider failure of its own is swallowed. What is
    /// left behind then is an incomplete multipart upload, which the bucket's lifecycle rules collect — a far
    /// smaller problem than a caller told its content stream was rate-limited.</summary>
    private static async Task AbortQuietlyAsync(Func<CancellationToken, Task> abort)
    {
        try
        {
            await abort(CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // Never mask the original failure with this one.
        }
    }
}
