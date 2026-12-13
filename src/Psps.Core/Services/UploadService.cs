using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Streams;

namespace Psps.Core.Services;

/// <summary>Single-shot upload pipeline (DS §6.1): validate → place and prepare
/// (<see cref="UploadPreparer"/>) → stream the body to a temp object, hashing on the way → commit
/// (<see cref="UploadCommitter"/>, steps 7-10). Resumable sessions run the same preparer and committer around
/// a different middle (see <see cref="UploadSessionService"/>), which is the whole point of the split: there
/// is exactly one implementation of placement fallback and exactly one of the commit seam.
///
/// <para>A committed upload's bytes are counted into its partition as
/// <c>psps_transfer_bytes_total{direction="in"}</c> (DS §13) — after the commit, so a body that was refused
/// (a digest mismatch, a wrong length, a provider failure) is never counted as having arrived.</para></summary>
public sealed class UploadService(
    INodeRepository nodes,
    NamespaceService namespaceService,
    UploadPreparer preparer,
    UploadCommitter committer,
    JobService jobs,
    ILogger<UploadService> log,
    IPspsMetrics? metrics = null)
{
    private readonly IPspsMetrics _metrics = metrics ?? NullPspsMetrics.Instance;

    /// <summary>FS §3.3: an upload refuses while a queued or running job holds a lock at, under or above the
    /// target path.</summary>
    private Task EnsureWritableAsync(VirtualPath path, CancellationToken ct) => jobs.EnsureNotLockedAsync(path, ct);

    public async Task<PutOutcome> PutAsync(PutRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path;
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        await EnsureWritableAsync(path, ct).ConfigureAwait(false);

        await namespaceService.EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);

        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (request.FailIfExists)
            {
                throw new PreconditionFailedException($"'{path}' already exists.");
            }

            if (existing.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is a folder.");
            }
        }

        // DS §6.1 steps 3-4 / FS §5.4: candidates from the placement engine, then RESERVE and PREPARE each in
        // turn until one succeeds. Nothing of the body is read until a prepare has succeeded, and there is no
        // fallback afterwards. A single-shot upload always knows its length (FS §5.5), so it always reserves.
        var prepared = await preparer.PrepareAsync(
            new PrepareRequest(path, request.Length, request.PartitionOverride, ReservationService.OwnerKindRequest, null),
            ct).ConfigureAwait(false);

        try
        {
            return await StreamAndCommitAsync(request, prepared, ct).ConfigureAwait(false);
        }
        catch
        {
            // Belt and braces for every failure path below: the success path already released the
            // reservation inside the commit transaction, and releasing twice is a no-op.
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>DS §6.1 steps 5-6 on the partition the preparer settled on: stream the body to the temp
    /// object, hashing on the way, verify whichever digests the client declared (SHA-256, MD5), then hand
    /// over to the committer.</summary>
    private async Task<PutOutcome> StreamAndCommitAsync(PutRequest request, Prepared prepared, CancellationToken ct)
    {
        var partition = prepared.Partition;
        var adapter = prepared.Adapter;
        var tempPath = prepared.TempPath;
        var options = new PutOptions(request.ContentType, request.Mtime, ExpectedSha256: request.ExpectedSha256);

        // Order matters: hashing sits inside length-enforcement, so the recorded hash covers exactly the
        // bytes accepted (never bytes beyond a declared-but-wrong Content-Length).
        await using var hashing = new HashingStream(request.Content);
        await using var lengthEnforced = new LengthEnforcingStream(hashing, request.Length);

        PutResult putResult;
        try
        {
            putResult = await adapter.PutAsync(tempPath, lengthEnforced, request.Length, options, ct).ConfigureAwait(false);
        }
        catch (LengthMismatchException)
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ValidationException("Request body length does not match Content-Length.");
        }
        catch (StorageQuotaExceededException ex)
        {
            // FS §5.4 step 6: fallback is only possible before the body is consumed — a client stream cannot
            // be rewound — so the partition gets exactly the bookkeeping a failed prepare would have given it
            // (a capacity shrink recorded, marked unhealthy) and the client gets a 507 and retries, by which
            // time placement will skip this partition.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            await preparer.RecordFailureAsync(partition, ex, ct).ConfigureAwait(false);

            throw new InsufficientStorageException($"Partition '{partition.Name}' rejected the upload: {ex.Message}")
            {
                Details = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["rejected"] = new List<object?> { PlacementService.Rejection(partition.Name, ex.Message) },
                },
            };
        }
        catch (StorageException ex) when (ex is StorageUnavailableException or StorageRateLimitedException or StorageAuthException)
        {
            // Same bookkeeping, but the provider is unavailable/rate-limited (503 ProviderError, retryable)
            // or its credentials are wrong. FS §5.4 makes only capacity and availability failures fallback
            // candidates and the body is gone by now either way, so all three propagate — but the partition
            // must still be marked unhealthy (and flagged auth_failure) or the very next request would pick
            // it again and the breaker would never learn (contracts.md "Health checks").
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            await preparer.RecordFailureAsync(partition, ex, ct).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        if (request.ExpectedSha256 is not null &&
            !string.Equals(request.ExpectedSha256, hashing.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ChecksumMismatchException(
                $"Expected SHA-256 '{request.ExpectedSha256}' but the uploaded content hashed to '{hashing.Sha256Hex}'.");
        }

        // Both digests are checked HERE, before the commit, and for the same reason: a rejected upload must
        // leave the path exactly as it was. Checking the MD5 after the commit — against the blob the commit
        // produced — would mean an overwrite had already replaced the previous content by the time the
        // client was told BadDigest, and the only way back would be to delete the key it thought it was
        // protecting. The MD5 costs nothing here: the hashing stream computed it on the way in.
        if (request.ExpectedMd5 is not null &&
            !string.Equals(request.ExpectedMd5, hashing.Md5Hex, StringComparison.OrdinalIgnoreCase))
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ChecksumMismatchException(
                $"Expected MD5 '{request.ExpectedMd5}' but the uploaded content hashed to '{hashing.Md5Hex}'.");
        }

        log.LogDebug("Streamed {Bytes} bytes to {Partition} for {Path}", putResult.Size, partition.Name, request.Path);

        var outcome = await committer.CommitAsync(
            new CommitInput(
                request.Path,
                partition,
                adapter,
                tempPath,
                putResult,
                hashing.Sha256Hex,
                hashing.Md5Hex,
                putResult.Size,
                $"\"{hashing.Md5Hex}\"",
                request.ContentType,
                request.Mtime,
                request.UserMeta,
                prepared.Reservation,
                request.FailIfExists),
            ct).ConfigureAwait(false);

        _metrics.TransferBytes(PspsMetricValues.In, partition.Name, putResult.Size);
        return outcome;
    }
}
