using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Ids;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Resumable REST uploads and (from M5) S3 multipart, both over the same <c>uploads</c> row
/// (DS §6.2). There is no in-memory session: every call re-hydrates the provider session from
/// <c>provider_session_json</c> and the running hash from <c>hash_state</c>, so a part can land on any process
/// and survive a restart. Concurrent calls for one upload are serialised by <see cref="UploadLocks"/>.
///
/// <para>Parts are forwarded to the provider — and fed to the hash — in strict order, whatever the adapter
/// says about unordered parts (ADR-0014). A part that arrives early is written to the bounded
/// <see cref="PartBufferService"/> and drained in order behind the part it was waiting for; when the budget
/// is full the client is told to retry from <c>nextPart</c>.</para>
///
/// <para>Completion runs exactly the same DS §6.1 steps 7-10 as a single-shot upload, through the shared
/// <see cref="UploadCommitter"/>.</para></summary>
public sealed partial class UploadSessionService(
    IUploadRepository uploads,
    INodeRepository nodes,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IReservationRepository reservationRows,
    IUnitOfWork uow,
    IClock clock,
    NamespaceService namespaceService,
    UploadPreparer preparer,
    UploadCommitter committer,
    PartBufferService partBuffer,
    UploadLocks locks,
    IPspsSettings settings,
    ILogger<UploadSessionService> log)
{
    internal const string StatusForwarded = "forwarded";
    internal const string StatusBuffered = "buffered";

    /// <summary>FS §6.2 <c>POST /v1/uploads</c>: validate, place, open the provider session as the prepare
    /// step's pre-flight (so a provider that refuses on capacity still falls back to the next partition), then
    /// persist the row. The session object itself is thrown away — everything needed to resume it is in
    /// <c>provider_session_json</c>.</summary>
    public async Task<UploadStatus> BeginAsync(BeginUploadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path;
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        if (request.Size is < 0)
        {
            throw new ValidationException("size must not be negative.");
        }

        await namespaceService.EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);

        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is a folder.");
            }

            if (!request.Overwrite)
            {
                throw new AlreadyExistsException($"'{path}' already exists.");
            }
        }

        // The id is generated first because it is the reservation's owner_id: DS §3.3 only lets startup
        // reconciliation keep an "upload" reservation whose owning row still exists.
        var uploadId = Id.New(Id.Upload);
        var upload = settings.Current.Upload;
        var options = new PutOptions(request.ContentType, request.Mtime, ExpectedSha256: request.ExpectedSha256);

        var prepared = await preparer.PrepareAsync(
            new PrepareRequest(
                path,
                request.Size,
                request.PartitionOverride,
                ReservationService.OwnerKindUpload,
                uploadId,
                async (candidate, innerCt) =>
                    await candidate.Adapter.BeginUploadAsync(candidate.TempPath, request.Size, options, innerCt).ConfigureAwait(false)),
            ct).ConfigureAwait(false);

        var session = (IUploadSession)prepared.PreflightResult!;
        string sessionJson;
        try
        {
            sessionJson = session.Serialize();
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        var row = new Upload
        {
            Id = uploadId,
            Kind = request.Kind,
            Path = path.Value,
            PartitionId = prepared.Partition.Id,
            DeclaredSize = request.Size,
            ExpectedSha256 = request.ExpectedSha256,
            ContentType = request.ContentType,
            Mtime = request.Mtime,
            UserMetaJson = null,
            PartSize = upload.PartSize,
            NextPart = 1,
            BytesReceived = 0,
            HashState = HashState.New().Export(),
            ProviderSessionJson = sessionJson,
            Overwrite = request.Overwrite,
            ApiKeyId = request.ApiKeyId,
            S3UploadId = null,
            TempPath = prepared.TempPath.Value,
            ReservationId = prepared.Reservation?.Id,
            CreatedAt = now,
            LastActivityAt = now,
            ExpiresAt = now + upload.SessionTtl,
        };

        try
        {
            await uploads.AddAsync(row, ct).ConfigureAwait(false);
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(prepared.Adapter, prepared.TempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            throw;
        }

        log.LogInformation(
            "Began resumable upload {UploadId} on partition {Partition} ({PartSize} byte parts)",
            uploadId,
            prepared.Partition.Name,
            row.PartSize);

        return ToStatus(row);
    }

    public async Task<UploadStatus> GetAsync(string uploadId, CancellationToken ct)
    {
        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        EnsureNotExpired(row);
        return ToStatus(row);
    }

    public async Task<IReadOnlyList<UploadStatus>> ListForKeyAsync(string apiKeyId, CancellationToken ct)
    {
        var rows = await uploads.ListByApiKeyAsync(apiKeyId, ct).ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.CreatedAt).Select(ToStatus)];
    }

    /// <summary>FS §6.2 <c>POST /v1/uploads/{id}/complete</c>: check every part is forwarded, finish the
    /// provider session, finalise the hash state, verify the expected SHA-256, then run DS §6.1 steps 7-10
    /// through the shared committer.</summary>
    public async Task<PutOutcome> CompleteAsync(string uploadId, string? sha256, CancellationToken ct)
    {
        using var handle = await locks.AcquireAsync(uploadId, ct).ConfigureAwait(false);

        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        EnsureNotExpired(row);

        var parts = await uploads.GetPartsAsync(uploadId, ct).ConfigureAwait(false);
        var forwarded = parts.Where(p => IsForwarded(p)).OrderBy(p => p.PartNumber).ToList();

        if (forwarded.Count == 0)
        {
            throw new ValidationException("Upload has no parts.");
        }

        // A buffered part still sitting on disk means the part it is waiting behind never arrived.
        if (parts.Count != forwarded.Count || forwarded.Count != row.NextPart - 1)
        {
            throw new PartOutOfOrderException(row.NextPart);
        }

        if (row.DeclaredSize is { } declared)
        {
            if (row.BytesReceived < declared)
            {
                throw new PartOutOfOrderException(row.NextPart);
            }

            if (row.BytesReceived != declared)
            {
                throw new ValidationException("incomplete upload");
            }
        }

        var partition = await LoadPartitionAsync(row, ct).ConfigureAwait(false);
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        PutResult putResult;
        var session = await adapter.ResumeUploadAsync(row.ProviderSessionJson, ct).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            putResult = await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
        }

        // DS §6.2: the object's SHA-256 is the one accumulated over the parts as they were forwarded, and is
        // never recomputed any other way.
        var state = HashState.Import(row.HashState);
        var sha = Convert.ToHexStringLower(state.Sha256.Finish());
        var md5 = Convert.ToHexStringLower(state.Md5.Finish());

        var expectedSha = row.ExpectedSha256 ?? sha256;
        if (expectedSha is not null && !string.Equals(expectedSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            await DiscardSessionAsync(row, adapter, abortProviderSession: false, ct).ConfigureAwait(false);
            throw new ChecksumMismatchException(
                $"Expected SHA-256 '{expectedSha}' but the uploaded content hashed to '{sha}'.");
        }

        // FS §6.4: a multi-part object gets the S3 composite ETag over the per-part MD5s, in order.
        var etag = forwarded.Count > 1
            ? CompositeETag.Quote(CompositeETag.Compute([.. forwarded.Select(p => Convert.FromHexString(p.Md5))]))
            : $"\"{md5}\"";

        var outcome = await committer.CommitAsync(
            new CommitInput(
                VirtualPath.Parse(row.Path),
                partition,
                adapter,
                ProviderPath.Parse(row.TempPath),
                putResult,
                sha,
                md5,
                putResult.Size,
                etag,
                row.ContentType,
                row.Mtime,
                UserMeta: null,
                ReservationHandle(row, partition),
                FailIfExists: false),
            ct).ConfigureAwait(false);

        await uploads.DeleteAsync(row.Id, ct).ConfigureAwait(false);
        await partBuffer.DeleteUploadFilesAsync(row.Id, ct).ConfigureAwait(false);

        return outcome;
    }

    /// <summary>FS §6.2 <c>DELETE /v1/uploads/{id}</c>: abandon the provider session, remove the temp object,
    /// the buffer files, the reservation and the row.</summary>
    public async Task AbortAsync(string uploadId, CancellationToken ct)
    {
        using var handle = await locks.AcquireAsync(uploadId, ct).ConfigureAwait(false);

        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        var partition = await partitions.GetByIdAsync(row.PartitionId, ct).ConfigureAwait(false);
        IStorageAdapter? adapter = null;
        if (partition is not null)
        {
            try
            {
                adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not reach partition {Partition} while aborting upload {UploadId}", partition.Name, uploadId);
            }
        }

        await DiscardSessionAsync(row, adapter, abortProviderSession: true, ct).ConfigureAwait(false);
    }

    /// <summary>DS §4.1: aborts every session whose <c>expires_at</c> has passed. Driven by the hosted
    /// <c>UploadCleanupService</c> in M3 and by the <c>upload-cleanup</c> job from M6. Returns how many
    /// sessions were removed; a failure on one never stops the sweep.</summary>
    public async Task<int> CleanupExpiredAsync(CancellationToken ct)
    {
        var expired = await uploads.ListExpiredAsync(clock.UtcNow, ct).ConfigureAwait(false);
        var removed = 0;

        foreach (var candidate in expired)
        {
            try
            {
                using var handle = await locks.AcquireAsync(candidate.Id, ct).ConfigureAwait(false);

                // Re-read under the lock: a request may have refreshed (or finished) the session between the
                // listing and now.
                var row = await uploads.GetByIdAsync(candidate.Id, ct).ConfigureAwait(false);
                if (row is null || row.ExpiresAt > clock.UtcNow)
                {
                    continue;
                }

                var partition = await partitions.GetByIdAsync(row.PartitionId, ct).ConfigureAwait(false);
                IStorageAdapter? adapter = null;
                if (partition is not null)
                {
                    adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
                }

                await DiscardSessionAsync(row, adapter, abortProviderSession: true, ct).ConfigureAwait(false);
                removed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Failed to clean up the expired upload {UploadId}", candidate.Id);
            }
        }

        if (removed > 0)
        {
            log.LogInformation("Upload cleanup removed {Count} expired upload sessions", removed);
        }

        return removed;
    }

    private static bool IsForwarded(UploadPart part) =>
        string.Equals(part.Status, StatusForwarded, StringComparison.Ordinal);

    private static UploadStatus ToStatus(Upload row) =>
        new(row.Id, row.NextPart, row.BytesReceived, row.PartSize, row.ExpiresAt, row.DeclaredSize, VirtualPath.Parse(row.Path));

    /// <summary>The reservation the row owns, as the entity the committer/preparer need. Only its id is ever
    /// used (release is by id), so it is rebuilt from the row rather than re-read.</summary>
    private static Reservation? ReservationHandle(Upload row, Partition partition) =>
        row.ReservationId is null
            ? null
            : new Reservation
            {
                Id = row.ReservationId,
                PartitionId = partition.Id,
                Bytes = row.DeclaredSize ?? 0,
                OwnerKind = ReservationService.OwnerKindUpload,
                OwnerId = row.Id,
                CreatedAt = row.CreatedAt,
            };

    private async Task<Upload> LoadAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);

        return await uploads.GetByIdAsync(uploadId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Upload '{uploadId}' was not found.");
    }

    private async Task<Partition> LoadPartitionAsync(Upload row, CancellationToken ct) =>
        await partitions.GetByIdAsync(row.PartitionId, ct).ConfigureAwait(false)
        ?? throw new NotFoundException($"Partition '{row.PartitionId}' for upload '{row.Id}' no longer exists.");

    private void EnsureNotExpired(Upload row)
    {
        if (row.ExpiresAt <= clock.UtcNow)
        {
            throw new UploadExpiredException($"Upload '{row.Id}' expired at {row.ExpiresAt:O}.");
        }
    }

    /// <summary>Tears a session down without committing anything: the provider session is abandoned (abort or
    /// just the temp object), the buffer files and the reservation go, and the row is deleted. Every provider
    /// step is best effort — the index must end up clean even when the provider is unreachable, and the
    /// upload-cleanup sweep collects any object left behind.</summary>
    private async Task DiscardSessionAsync(Upload row, IStorageAdapter? adapter, bool abortProviderSession, CancellationToken ct)
    {
        if (adapter is not null)
        {
            if (abortProviderSession)
            {
                try
                {
                    var session = await adapter.ResumeUploadAsync(row.ProviderSessionJson, ct).ConfigureAwait(false);
                    await using (session.ConfigureAwait(false))
                    {
                        await session.AbortAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Failed to abort the provider session for upload {UploadId}", row.Id);
                }
            }

            await TempObjectCleanup.DeleteBestEffortAsync(adapter, ProviderPath.Parse(row.TempPath)).ConfigureAwait(false);
        }

        if (row.ReservationId is not null)
        {
            try
            {
                await reservationRows.ReleaseAsync(row.ReservationId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to release the reservation for upload {UploadId}", row.Id);
            }
        }

        await partBuffer.DeleteUploadFilesAsync(row.Id, ct).ConfigureAwait(false);
        await uploads.DeleteAsync(row.Id, ct).ConfigureAwait(false);
    }
}
