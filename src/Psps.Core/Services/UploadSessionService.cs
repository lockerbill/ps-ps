using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Ids;
using Psps.Core.Jobs;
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
    JobService jobs,
    IPspsSettings settings,
    ILogger<UploadSessionService> log,
    IPspsMetrics? metrics = null) : IUploadSessionAborter
{
    /// <summary>Where a forwarded part's bytes are counted into the session's partition (DS §13).</summary>
    private readonly IPspsMetrics _metrics = metrics ?? NullPspsMetrics.Instance;

    internal const string StatusForwarded = "forwarded";
    internal const string StatusBuffered = "buffered";

    /// <summary>FS §3.3: beginning a session refuses while a queued or running job holds a lock at, under or
    /// above the target path — the same guard a single-shot PUT takes.</summary>
    private Task EnsureWritableAsync(VirtualPath path, CancellationToken ct) => jobs.EnsureNotLockedAsync(path, ct);

    /// <summary>FS §6.2 <c>POST /v1/uploads</c>: validate, place, open the provider session as the prepare
    /// step's pre-flight (so a provider that refuses on capacity still falls back to the next partition), then
    /// persist the row. The session object itself is then thrown away — everything needed to resume it is in
    /// <c>provider_session_json</c> — but only after the row exists, so the folder it writes into is covered
    /// throughout (ADR-0032).</summary>
    public async Task<UploadStatus> BeginAsync(BeginUploadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path;
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        await EnsureWritableAsync(path, ct).ConfigureAwait(false);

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
        // An S3 multipart upload has no fixed part size: the client picks each part's length within S3's own
        // bounds, so part_size is recorded as 0 and ignored (contracts "Multipart on the S3 surface").
        var isS3 = string.Equals(request.Kind, KindS3, StringComparison.Ordinal);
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
        catch
        {
            // Nothing was persisted, so the object opened by the pre-flight and the space held for it would
            // otherwise be leaked until the cleanup sweep.
            await session.DisposeAsync().ConfigureAwait(false);
            await TempObjectCleanup.DeleteBestEffortAsync(prepared.Adapter, prepared.TempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            throw;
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
            UserMetaJson = SerializeUserMeta(request.UserMeta),
            PartSize = isS3 ? 0 : upload.PartSize,
            NextPart = 1,
            BytesReceived = 0,
            HashState = HashState.New().Export(),
            ProviderSessionJson = sessionJson,
            Overwrite = request.Overwrite,
            ApiKeyId = request.ApiKeyId,
            S3UploadId = isS3 ? NewS3UploadId() : null,
            TempPath = prepared.TempPath.Value,
            ReservationId = prepared.Reservation?.Id,
            CreatedAt = now,
            LastActivityAt = now,
            ExpiresAt = now + upload.SessionTtl,
        };

        // The row goes in BEFORE the session is let go (ADR-0032). The open session holds the folder lease on
        // the target's parent chain, so no empty-folder delete can run until it is disposed; from the moment
        // the row exists, that delete's open-upload probe sees it. Disposing first would leave a window in
        // which neither covers the folder.
        try
        {
            await uploads.AddAsync(row, ct).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: a dispose that fails must neither skip the cleanup below nor mask the insert's own
            // failure, which is what the caller needs to see.
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeEx)
            {
                log.LogWarning(
                    disposeEx,
                    "Could not dispose the provider session of upload {UploadId} on partition {Partition} after its row failed to insert",
                    uploadId,
                    prepared.Partition.Name);
            }

            await TempObjectCleanup.DeleteBestEffortAsync(prepared.Adapter, prepared.TempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            throw;
        }

        await session.DisposeAsync().ConfigureAwait(false);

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

    /// <summary>Every session on the server, whoever owns it — <c>GET /v1/uploads?all=true</c> (admin only,
    /// FS §6.2).</summary>
    public async Task<IReadOnlyList<UploadStatus>> ListAllAsync(CancellationToken ct)
    {
        var rows = await uploads.ListAllAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.CreatedAt).Select(ToStatus)];
    }

    /// <summary>The API key that began <paramref name="uploadId"/>, or null when there is no such session.
    /// The REST layer needs it to enforce FS §6.2 ownership (another key must see 404, never the session).</summary>
    public async Task<string?> GetOwnerApiKeyIdAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        var row = await uploads.GetByIdAsync(uploadId, ct).ConfigureAwait(false);
        return row?.ApiKeyId;
    }

    /// <summary>FS §6.2 <c>POST /v1/uploads/{id}/complete</c>: check every part is forwarded, finish the
    /// provider session, finalise the hash state, verify the expected SHA-256, then run DS §6.1 steps 7-10
    /// through the shared committer.
    ///
    /// <para>The path lock is checked HERE as well as in <see cref="BeginAsync"/> (DS §8.2). A session lives
    /// for <c>upload.sessionTtl</c> — a day by default — so it can easily have been begun before the folder
    /// job that now locks its subtree existed, and this is the call that actually puts a live file there. A
    /// <c>folder-delete</c> would then hit the <c>parent_id</c> RESTRICT FK when its folder rows go; a
    /// <c>folder-copy</c> would find something in the way at a destination path and fail identically on
    /// every re-queue. 409 <c>JobConflict</c> is the right answer: the session stays, and the client can
    /// complete it once the job has finished. The part writes are deliberately not checked — they forward
    /// bytes to a provider temporary and put nothing in the locked tree.</para></summary>
    public async Task<PutOutcome> CompleteAsync(string uploadId, string? sha256, CancellationToken ct)
    {
        using var handle = await locks.AcquireAsync(uploadId, ct).ConfigureAwait(false);

        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        EnsureNotExpired(row);

        await EnsureWritableAsync(VirtualPath.Parse(row.Path), ct).ConfigureAwait(false);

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

        // Before anything is torn down: an S3 upload whose non-final parts are too small stays open, so the
        // client can abort it or replace the offending part.
        if (IsS3(row))
        {
            EnsureS3PartSizes(forwarded);
        }

        var partition = await LoadPartitionAsync(row, ct).ConfigureAwait(false);
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        PutResult putResult;
        try
        {
            var session = await ResumeAsync(row, adapter, ct).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                putResult = await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
            }
        }
        catch (StorageSessionLostException ex)
        {
            throw await AbandonSessionLostAsync(row, adapter, ex).ConfigureAwait(false);
        }

        // The hash, the recorded size and the object the provider actually assembled must agree; if they do
        // not, the blob would be committed with a hash that is not the hash of its bytes.
        if (putResult.Size != row.BytesReceived)
        {
            throw await AbandonCorruptedAsync(
                row,
                adapter,
                $"the provider reports {putResult.Size} bytes but {row.BytesReceived} were forwarded",
                inner: null).ConfigureAwait(false);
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

        PutOutcome outcome;
        try
        {
            outcome = await committer.CommitAsync(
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
                    DeserializeUserMeta(row.UserMetaJson),
                    ReservationHandle(row, partition),
                    // The session's own overwrite flag, decided at begin time (FS §6.2) — without this a
                    // session started with overwrite=false would happily replace a file that appeared while
                    // it was in flight.
                    FailIfExists: !row.Overwrite),
                ct).ConfigureAwait(false);
        }
        catch (PreconditionFailedException)
        {
            // This is the FailIfExists: !row.Overwrite above coming back: the committer signals "a live node
            // is already there" as PreconditionFailed, and BeginAsync reports the same situation as
            // AlreadyExists, so the client sees one error whether the node was there at begin time or
            // appeared while the upload was in flight.
            await AbandonAfterFailedCommitAsync(row).ConfigureAwait(false);
            throw new AlreadyExistsException($"'{row.Path}' already exists.");
        }
        catch
        {
            // The committer has already disposed of the temp object (and released the reservation) on every
            // failure path, and the provider session is completed, so this upload can never be resumed:
            // leaving the row would only hand the client a session that fails forever.
            await AbandonAfterFailedCommitAsync(row).ConfigureAwait(false);
            throw;
        }

        // CancellationToken.None, like AbandonAfterFailedCommitAsync: the commit has already succeeded, so a
        // client that hangs up right here must not leave a zombie row and its buffer files behind.
        await uploads.DeleteAsync(row.Id, CancellationToken.None).ConfigureAwait(false);
        await partBuffer.DeleteUploadFilesAsync(row.Id, CancellationToken.None).ConfigureAwait(false);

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

    /// <summary>DS §4.1: aborts every session whose <c>expires_at</c> has passed. Driven by the scheduled
    /// <c>upload-cleanup</c> job (DS §8.9). Returns how many sessions were removed; a failure on one never
    /// stops the sweep.</summary>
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
        new(
            row.Id,
            row.NextPart,
            row.BytesReceived,
            row.PartSize,
            row.ExpiresAt,
            row.DeclaredSize,
            VirtualPath.Parse(row.Path),
            row.Kind,
            row.ContentType,
            DeserializeUserMeta(row.UserMetaJson),
            row.S3UploadId,
            row.CreatedAt,
            row.LastActivityAt);

    private static string? SerializeUserMeta(IReadOnlyDictionary<string, string>? userMeta) =>
        userMeta is null ? null : JsonSerializer.Serialize(userMeta);

    private static IReadOnlyDictionary<string, string>? DeserializeUserMeta(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json);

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

    /// <summary>Re-hydrates the provider session for <paramref name="row"/> and rewinds it to the position the
    /// index records. The rewind is what closes ADR-0017's crash window: a part that reached the provider
    /// before the transaction recording it committed leaves the object ahead of the row, and
    /// <see cref="IUploadSession.RewindAsync"/> discards it so only that one part is re-sent. An adapter that
    /// refuses the persisted state, or cannot reach the recorded position (the object is gone, or holds fewer
    /// bytes than the row says were forwarded), means this upload can never be finished: it is torn down and
    /// the client is told to start again.</summary>
    private async Task<IUploadSession> ResumeAsync(Upload row, IStorageAdapter adapter, CancellationToken ct)
    {
        try
        {
            var session = await adapter.ResumeUploadAsync(row.ProviderSessionJson, ct).ConfigureAwait(false);
            try
            {
                await session.RewindAsync(row.BytesReceived, row.NextPart, ct).ConfigureAwait(false);
                return session;
            }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (StorageSessionLostException)
        {
            // The provider has forgotten the session outright. Distinguished from the state mismatch below
            // because the answer differs: UploadCorrupted (409) says the recorded state no longer matches
            // what the provider holds, while this says the session itself is gone — 410 UploadExpired, the
            // same answer an expired row gets, which is what tells a client to start a new upload. Rethrown
            // as itself so the ONE caller-level handler tears the session down (this method is called from
            // inside an `await using`, where a teardown would race the dispose).
            throw;
        }
        catch (StorageException ex) when (ex is not (StorageAuthException
            or StorageRateLimitedException
            or StorageUnavailableException
            or StorageQuotaExceededException))
        {
            // Only a state mismatch destroys a session. The four subtypes excluded above say something about
            // the PROVIDER (credentials, throttling, an outage, a full account), not about the recorded
            // state: they propagate as themselves (the HTTP layer maps them to 502/503) and the client can
            // resume the very same upload once the fault clears.
            throw await AbandonCorruptedAsync(row, adapter, "the provider no longer matches the recorded session state", ex)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Teardown for a session the PROVIDER has dropped (<see cref="StorageSessionLostException"/>):
    /// the row, its parts, its buffer files and its reservation all go, the temporary object is discarded
    /// best effort, and the caller is told the upload expired. The provider session itself is NOT aborted —
    /// it is what the provider just said it no longer has. Returns the error so callers read as
    /// <c>throw await AbandonSessionLostAsync(...)</c>.</summary>
    private async Task<UploadExpiredException> AbandonSessionLostAsync(Upload row, IStorageAdapter? adapter, StorageSessionLostException cause)
    {
        log.LogWarning(cause, "The provider dropped the session for upload {UploadId}", row.Id);

        // CancellationToken.None for the same reason as every other teardown here: the caller's token may
        // already be cancelled, and the row must not survive a session nobody can resume.
        await DiscardSessionAsync(row, adapter, abortProviderSession: false, CancellationToken.None).ConfigureAwait(false);

        return new UploadExpiredException(
            $"Upload '{row.Id}' is no longer known to the provider; start the upload again.");
    }

    /// <summary>Tears an unrecoverable session down and returns the error to throw. Never itself throws the
    /// exception, so callers read as <c>throw await AbandonCorruptedAsync(...)</c> and the compiler still
    /// sees the flow ending.</summary>
    private async Task<UploadCorruptedException> AbandonCorruptedAsync(
        Upload row,
        IStorageAdapter? adapter,
        string reason,
        Exception? inner)
    {
        log.LogError(inner, "Upload {UploadId} cannot be resumed: {Reason}", row.Id, reason);

        // CancellationToken.None, like AbandonAfterFailedCommitAsync: the caller's token may already be
        // cancelled (a client that hung up mid-complete), and the row and its buffer files must go either
        // way — an unusable session left behind would only fail again on every later call.
        await DiscardSessionAsync(row, adapter, abortProviderSession: false, CancellationToken.None).ConfigureAwait(false);

        return new UploadCorruptedException(
            $"Upload '{row.Id}' can no longer be resumed ({reason}); start a new upload.");
    }

    /// <summary>Teardown for a session whose commit failed: the provider side is already the committer's
    /// business (temp object gone, reservation released — releasing twice is a no-op), so this only removes
    /// the row, its part rows and its buffer files. Uses <see cref="CancellationToken.None"/>: a client that
    /// gave up mid-complete is exactly when the zombie row most needs removing.</summary>
    private Task AbandonAfterFailedCommitAsync(Upload row) =>
        DiscardSessionAsync(row, adapter: null, abortProviderSession: false, CancellationToken.None);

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
