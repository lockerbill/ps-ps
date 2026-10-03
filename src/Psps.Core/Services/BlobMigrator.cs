using Microsoft.Extensions.Logging;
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
using Psps.Core.Streams;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>What one migration achieved, for the job that asked for it.</summary>
public sealed record MigrateOutcome(string BlobId, long Bytes, string FromPartitionId, string ToPartitionId);

/// <summary>DS §8.6 <c>MigrateBlob</c>: the only thing in ps-ps that moves a blob between partitions, used by
/// the single-file <c>migrate</c> job and (from M8 on) by <c>drain</c> and <c>rebalance</c>.
///
/// <para>The shape is the upload pipeline's, turned inside out. The source is read through the bandwidth
/// governor and a hashing stream; the bytes land under a <c>.psps-upload-*</c> temporary name on the target;
/// the SHA-256 computed on the wire must equal <c>blobs.sha256</c> before anything else happens; the temporary
/// is then moved onto the HOLDER's location on the target — the mirrored live path, or the
/// <c>.psps-trash/&lt;holderNodeId&gt;/</c> slot plus its sidecar (DS §3.3's holder rule) — and only then does
/// the index move.</para>
///
/// <para><b>The commit is a compare-and-swap.</b> Nothing holds the blob row for the minutes a transfer takes,
/// so the committing transaction re-reads it and requires that its partition, holder and <c>provider_ref</c>
/// are still the ones the copy started from, and that the holder node's state, path and trash slot are too
/// (the copy was written to the location those named). If they are not, somebody else re-homed, moved,
/// renamed or migrated this blob meanwhile: the transaction rolls back, the copy on the target is cleaned up and the caller gets
/// <see cref="MigrationSupersededException"/>. That is what lets a drain and a folder job run over the same
/// blob without a lock spanning the transfer. The re-read and the commit themselves run under the blob's
/// <see cref="BlobLocks"/> entry, so they can never fall between another holder decision's provider move and
/// its commit.</para>
///
/// <para><b>Node rows never change.</b> It is the blob that migrates, so every reference to it follows for
/// free, and reads keep working throughout: until the commit the index still points at the source object,
/// which is still there.</para>
///
/// <para><b>Deletes.</b> Exactly two of FS §7's bullets are reachable from here — "deleting the source after a
/// successful migration" (best effort, after the commit: a source the provider refuses to delete is a stray
/// object, not a reason to undo a migration that is already committed) and "discarding an upload temporary" /
/// "cleaning up a brand-new object whose index commit failed after it had already been moved to its final
/// path", both of which only ever touch the copy this migration itself just wrote to the target.</para></summary>
public sealed class BlobMigrator(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    ReservationService reservations,
    JobService jobs,
    TransferGovernor governor,
    IUnitOfWork uow,
    BlobLocks blobLocks,
    IPspsSettings settings,
    IClock clock,
    ILogger<BlobMigrator> log)
{
    private readonly CaseGuard _caseGuard = new(nodes, blobs, partitions, adapters, log);

    /// <summary>Streams <paramref name="blob"/> from its partition to <paramref name="target"/> and commits it
    /// at the holder's location there.
    ///
    /// <para>Throws <see cref="ValidationException"/> (the target is the source, or is not active),
    /// <see cref="PartitionUnavailableException"/> (the source cannot be read),
    /// <see cref="InsufficientStorageException"/> (the target refused the reservation),
    /// <see cref="JobConflictException"/> (another job holds the live holder's path),
    /// <see cref="ConflictException"/> (the live holder's path differs only by letter case from a sibling on a
    /// case-insensitive target, ADR-0031),
    /// <see cref="MigrationSupersededException"/> (the blob row, or where its holder is, changed under us —
    /// the caller skips and moves on) and <see cref="IntegrityException"/> (the bytes did not hash to <c>blobs.sha256</c>; the blob is
    /// marked <c>hash-mismatch</c> and the source is untouched).</para>
    ///
    /// <para><paramref name="bytes"/> is reported in INCREMENTS as the copy streams.</para></summary>
    public async Task<MigrateOutcome> MigrateAsync(
        Blob blob,
        Partition target,
        string jobId,
        IProgress<long>? bytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(target);

        if (string.Equals(target.Id, blob.PartitionId, StringComparison.Ordinal))
        {
            throw new ValidationException($"Blob '{blob.Id}' is already on partition '{target.Name}'.");
        }

        // Unusable (the operator switched it off, or the breaker opened) is not the same answer as "not a
        // legal target": a drain or a rebalance skips the first and retries later, and REST answers 503 for
        // it, whereas read-only and draining are decisions the caller has to change.
        if (target.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new PartitionUnavailableException(target.Name, $"Partition '{target.Name}' is {target.State}.");
        }

        if (target.State != PartitionState.Active)
        {
            throw new ValidationException($"Partition '{target.Name}' is {target.State}; a migration target must be active.");
        }

        var source = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        if (source.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new PartitionUnavailableException(source.Name, $"Partition '{source.Name}' is {source.State}.");
        }

        var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Node '{blob.HolderNodeId}' not found.");

        // A live holder's object lands on its mirrored path, which a folder job may be rewriting (FS §3.3).
        // A trash slot is never locked by anything, so a trashed holder needs no check.
        if (holder.State != NodeState.Trashed)
        {
            var holderPath = VirtualPath.Parse(holder.Path);
            await jobs.EnsureNotLockedAsync(holderPath, ct).ConfigureAwait(false);

            // ADR-0031: the mirrored path must be one the target can hold. On a case-insensitive target a live
            // sibling spelled the same but for letter case would share one provider name with it, so the
            // migration is refused before anything is reserved or copied; a drain or rebalance skips the
            // blob and names it. A trash slot is a name unique to its node and needs no guard.
            await _caseGuard.EnsureNoCaseSiblingAsync([target], holderPath, excludingNodeId: holder.Id, ct).ConfigureAwait(false);
        }

        var reservation = await reservations
            .TryReserveAsync(target, blob.Size, ReservationService.OwnerKindJob, jobId, ct)
            .ConfigureAwait(false)
            ?? throw new InsufficientStorageException($"Partition '{target.Name}' cannot take {blob.Size} more bytes.");

        var sourceAdapter = await adapters.GetAsync(source, ct).ConfigureAwait(false);
        var targetAdapter = await adapters.GetAsync(target, ct).ConfigureAwait(false);

        var originalRef = new ProviderRef(blob.ProviderRef);

        // What the commit's compare-and-swap will hold the holder row to. Captured here, before any byte
        // moves, for the same reason the blob's own values are: minutes pass, and the row may not be the one
        // this migration started from by the time it is written.
        var holderAtStart = new HolderSnapshot(holder.Id, holder.State, holder.Path, holder.TrashProviderRef);
        var destination = BlobService.LocationOf(holder);
        var temp = destination.Parent.Combine(Uploads.UploadNames.NewTempName(destination.Name));

        var hashes = HashState.New();
        PutResult put;
        try
        {
            // Idempotent, and the target has never seen this path before: the same thing UploadPreparer does
            // before it writes an upload's temporary.
            await targetAdapter.EnsureFolderAsync(destination.Parent, ct).ConfigureAwait(false);
            put = await CopyToTemporaryAsync(sourceAdapter, targetAdapter, blob, holder, temp, hashes, bytes, ct).ConfigureAwait(false);
        }
        catch
        {
            await DiscardTargetCopyAsync(targetAdapter, temp).ConfigureAwait(false);
            await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
            throw;
        }

        var computed = Convert.ToHexStringLower(hashes.Sha256.Finish());
        if (!string.Equals(computed, blob.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // The source's bytes are not what the index says they are, so this migration cannot prove it
            // copied the right content: only the copy it just made is deleted, and the source stays exactly
            // where it is for an operator (or M8's scrub) to look at.
            await DeleteBestEffortAsync(targetAdapter, put.Ref, "the target copy of a hash-mismatched blob").ConfigureAwait(false);
            await MarkHashMismatchAsync(blob, computed, ct).ConfigureAwait(false);
            await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);

            throw new IntegrityException(
                blob.Id,
                $"migration read a different SHA-256 than the index records ({computed} != {blob.Sha256})");
        }

        TransferResult moved;
        try
        {
            moved = await targetAdapter.MoveAsync(put.Ref, destination, ct).ConfigureAwait(false);
        }
        catch
        {
            await DeleteBestEffortAsync(targetAdapter, put.Ref, "an upload temporary").ConfigureAwait(false);
            await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
            throw;
        }

        // The value the scrub will compare against has to describe the object that is actually there, so it
        // is the target's — and the MOVE's wins over the PUT's when the move rewrote the object, while a null
        // from the move means "unchanged, keep what the put reported" (ADR-0016).
        var committed = moved.ProviderHash is null
            ? new CommittedObject(moved.Ref.Json, put.ProviderHash, put.ProviderHashKind)
            : new CommittedObject(moved.Ref.Json, moved.ProviderHash, moved.ProviderHashKind);

        var trashed = holderAtStart.Trashed;
        try
        {
            if (trashed)
            {
                await BlobService
                    .WriteSidecarAsync(targetAdapter, holder.Id, BlobService.SidecarFor(holder, blob, clock.UtcNow), ct)
                    .ConfigureAwait(false);
            }

            // The compare-and-swap runs under the blob's lock (DS §8.3 Concurrency): a trash, restore or
            // reference change of this blob moves the object and THEN commits the row it read under that lock,
            // so a re-read outside it could still see the old row in that gap, commit the target copy, and be
            // overwritten a moment later — leaving an orphan at the live mirrored path on the target that a
            // rescan would adopt. Held for the transaction only; nothing else is held while it waits.
            using (await blobLocks.AcquireAsync(blob.Id, ct).ConfigureAwait(false))
            {
                await uow.RunInTransactionAsync(
                    innerCt => CommitAsync(blob, holderAtStart, source, target, originalRef, committed, reservation, innerCt),
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // The object is on the target at its final name and NOTHING in the index points at it: the
            // commit rolled back, so the blob row still describes the source object, which is untouched.
            // This copy is therefore a brand-new orphan and deleting it destroys nothing (FS §7).
            await DeleteBestEffortAsync(targetAdapter, moved.Ref, "the target copy of an uncommitted migration").ConfigureAwait(false);
            if (trashed)
            {
                await DeleteSidecarBestEffortAsync(targetAdapter, holder.Id).ConfigureAwait(false);
            }

            await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
            throw;
        }

        // Only now that the transaction has really committed: the caller's snapshot is what a job reports and
        // what a drain carries into its next step.
        blob.PartitionId = target.Id;
        blob.ProviderRef = committed.Ref;
        blob.ProviderHash = committed.ProviderHash;
        blob.ProviderHashKind = committed.ProviderHashKind;

        await DeleteSourceAsync(sourceAdapter, blob, source, originalRef, trashed ? holder.Id : null).ConfigureAwait(false);

        log.LogInformation(
            "Migrated blob {BlobId} ({Bytes} bytes) from partition {FromPartitionId} to {ToPartitionId}",
            blob.Id,
            blob.Size,
            source.Id,
            target.Id);

        return new MigrateOutcome(blob.Id, blob.Size, source.Id, target.Id);
    }

    /// <summary>Reads the source once, through the governor, the progress sink and a hashing stream, and
    /// writes it to <paramref name="temp"/> on the target — one request when the blob fits in a part, ordered
    /// parts when it does not (DS §6.2). Nothing is ever buffered: the destination pulls the source.</summary>
    private async Task<PutResult> CopyToTemporaryAsync(
        IStorageAdapter sourceAdapter,
        IStorageAdapter targetAdapter,
        Blob blob,
        Node holder,
        ProviderPath temp,
        HashState hashes,
        IProgress<long>? bytes,
        CancellationToken ct)
    {
        var options = new PutOptions(holder.ContentType, holder.Mtime, ExpectedSha256: blob.Sha256);
        var partSize = settings.Current.Upload.PartSize;

        // Every layer disposes the one it wraps, so only the outermost is owned here.
        var provider = await sourceAdapter.OpenReadAsync(new ProviderRef(blob.ProviderRef), null, ct).ConfigureAwait(false);
        Stream reading = new GovernedReadStream(provider, governor);
        if (bytes is not null)
        {
            reading = new ProgressReadStream(reading, bytes);
        }

        // The blob's recorded size is what the target is told to expect, so a source that ends early fails
        // the transfer (TruncatedContentException) instead of committing a short object.
        await using var content = new LengthCheckedReadStream(
            new HashStateStream(reading, hashes), blob.Size, (_, _) => Task.CompletedTask);

        if (blob.Size <= partSize)
        {
            return await targetAdapter.PutAsync(temp, content, blob.Size, options, ct).ConfigureAwait(false);
        }

        await using var session = await targetAdapter.BeginUploadAsync(temp, blob.Size, options, ct).ConfigureAwait(false);

        try
        {
            var remaining = blob.Size;
            var partNumber = 1;
            while (remaining > 0)
            {
                var length = Math.Min(partSize, remaining);

                // A window over the ONE hashing read, so the hash is advanced strictly in part order and the
                // adapter cannot dispose the source out from under the next part.
                var part = new PartWindowStream(content, length);
                await session.WritePartAsync(partNumber, part, length, ct).ConfigureAwait(false);

                // DS §5 requires an adapter to read the content it is handed to end-of-stream. One that stops
                // early leaves the rest of the part unread, so the SHA-256 computed over the source would
                // come out wrong through no fault of the source — and the comparison below would then mark a
                // healthy blob corrupt on the strength of a TARGET-side fault. Fail the copy instead: the
                // session is aborted, the reservation goes back and the blob is left alone.
                if (part.Position != length)
                {
                    throw new InvalidOperationException(
                        $"The target read only {part.Position} of {length} bytes of part {partNumber} of blob {blob.Id}.");
                }

                partNumber++;
                remaining -= length;
            }

            return await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
        }
        catch
        {
            // An unfinished multipart upload is not an object, so the temp-path cleanup the caller runs
            // cannot see it: S3 would keep charging for its parts until a lifecycle rule noticed. Best
            // effort — a provider that will not abort leaves exactly what a crashed process would.
            try
            {
                await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception abortEx)
            {
                log.LogWarning(abortEx, "Failed to abort a migration's multipart upload on the target");
            }

            throw;
        }
    }

    /// <summary>The compare-and-swap commit. Re-reads the blob and refuses to write unless it is still the
    /// row the copy started from; then the blob moves partitions, the trashed holder's
    /// <c>trash_provider_ref</c> follows the object, both partitions' <c>used_bytes</c> move together and the
    /// reservation goes — all in the one transaction, so the two partitions' figures are never briefly both
    /// right or both wrong (DS §3.3).</summary>
    private async Task CommitAsync(
        Blob blob,
        HolderSnapshot holderAtStart,
        Partition source,
        Partition target,
        ProviderRef originalRef,
        CommittedObject committed,
        Reservation reservation,
        CancellationToken ct)
    {
        var current = await blobs.GetByIdAsync(blob.Id, ct).ConfigureAwait(false);
        if (current is null ||
            !string.Equals(current.PartitionId, source.Id, StringComparison.Ordinal) ||
            !string.Equals(current.HolderNodeId, holderAtStart.Id, StringComparison.Ordinal) ||
            !string.Equals(current.ProviderRef, originalRef.Json, StringComparison.Ordinal))
        {
            throw new MigrationSupersededException(blob.Id);
        }

        // The holder row gets the SAME compare-and-swap as the blob: its state, its path and its trash slot
        // decide where the copy had to land (BlobService.LocationOf), so a holder that was renamed, moved,
        // trashed or restored during the transfer means the copy sits at a stale location. The blob row alone
        // cannot tell: an id-addressed provider (Drive, OneDrive, Dropbox) keeps provider_ref across a rename.
        // A trashed holder is written from the RE-READ instance: a node write marks every column modified, so
        // writing back the copy loaded before the transfer would stamp minutes-old values over a restore, a
        // purge or a re-home that landed meanwhile. Every check runs before ANY write, so a superseded holder
        // leaves nothing half-written even where the caller's transaction cannot roll back for us.
        var holder = await nodes.GetByIdAsync(holderAtStart.Id, ct).ConfigureAwait(false);
        if (holder is null ||
            holder.State != holderAtStart.State ||
            !string.Equals(holder.Path, holderAtStart.Path, StringComparison.Ordinal) ||
            !string.Equals(holder.TrashProviderRef, holderAtStart.TrashProviderRef, StringComparison.Ordinal))
        {
            throw new MigrationSupersededException(blob.Id);
        }

        current.PartitionId = target.Id;
        current.ProviderRef = committed.Ref;
        current.ProviderHash = committed.ProviderHash;
        current.ProviderHashKind = committed.ProviderHashKind;
        await blobs.UpdateAsync(current, ct).ConfigureAwait(false);

        if (holderAtStart.Trashed)
        {
            holder.TrashProviderRef = committed.Ref;
            await nodes.UpdateAsync(holder, ct).ConfigureAwait(false);
        }

        await partitions.AdjustUsedBytesAsync(source.Id, -blob.Size, ct).ConfigureAwait(false);
        await partitions.AdjustUsedBytesAsync(target.Id, blob.Size, ct).ConfigureAwait(false);
        await reservations.ReleaseAsync(reservation, ct).ConfigureAwait(false);
    }

    /// <summary>Where the object ended up on the target and the provider hash that now describes it.</summary>
    private sealed record CommittedObject(string Ref, string? ProviderHash, string? ProviderHashKind);

    /// <summary>The holder facts the commit holds the node row to, as they were before the transfer.</summary>
    private sealed record HolderSnapshot(string Id, NodeState State, string Path, string? TrashProviderRef)
    {
        public bool Trashed => State == NodeState.Trashed;
    }

    /// <summary>FS §7's "deleting the source after a successful migration", plus the slot's sidecar when the
    /// holder was trashed. Best effort and AFTER the commit: the index already describes the target copy, so
    /// a provider that refuses leaves a stray object for the scrub rather than a broken migration. The
    /// warning names ids only — never the user's path.</summary>
    private async Task DeleteSourceAsync(
        IStorageAdapter sourceAdapter,
        Blob blob,
        Partition source,
        ProviderRef originalRef,
        string? trashedHolderId)
    {
        try
        {
            await sourceAdapter.DeleteAsync(originalRef, CancellationToken.None).ConfigureAwait(false);

            if (trashedHolderId is not null)
            {
                await BlobService.DeleteSidecarAsync(sourceAdapter, trashedHolderId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(
                ex,
                "Migrated blob {BlobId} but could not delete its source object on partition {PartitionId}; it is now a stray object",
                blob.Id,
                source.Id);
        }
    }

    /// <summary>Records the mismatch on the blob in a transaction of its own, so the finding survives the
    /// <see cref="IntegrityException"/> that is about to be thrown. It is a verdict like any other (DS §8.7):
    /// a compare-and-update on the identity the bytes were read from. Nothing here owns the blob, and a row
    /// that moved under this copy belongs to whoever moved it — a finding about the bytes THIS run read must
    /// not be stamped onto the object somebody else has put there.</summary>
    private async Task MarkHashMismatchAsync(Blob blob, string computed, CancellationToken ct)
    {
        var wrote = await uow.RunInTransactionAsync(
            innerCt => blobs.TryStampVerdictAsync(
                new BlobVerdict(
                    blob.Id,
                    blob.PartitionId,
                    blob.HolderNodeId,
                    blob.ProviderRef,
                    VerifyStatus.HashMismatch,
                    $"migration read {computed}, expected {blob.Sha256}",
                    clock.UtcNow),
                innerCt),
            ct).ConfigureAwait(false);

        if (!wrote)
        {
            log.LogInformation(
                "Blob {BlobId} moved while it was being migrated; the hash mismatch was not stamped onto the row",
                blob.Id);
        }
    }

    /// <summary>Drops a temporary that may never have been created — the copy can fail before, during or
    /// after the first byte, and only a <c>StatAsync</c> can tell.</summary>
    private static Task DiscardTargetCopyAsync(IStorageAdapter targetAdapter, ProviderPath temp) =>
        TempObjectCleanup.DeleteBestEffortAsync(targetAdapter, temp);

    private async Task DeleteBestEffortAsync(IStorageAdapter adapter, ProviderRef @ref, string what)
    {
        try
        {
            await adapter.DeleteAsync(@ref, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to clean up {What} left by a migration", what);
        }
    }

    private async Task DeleteSidecarBestEffortAsync(IStorageAdapter adapter, string nodeId)
    {
        try
        {
            await BlobService.DeleteSidecarAsync(adapter, nodeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to clean up the trash sidecar of node {NodeId} left by a migration", nodeId);
        }
    }

    private async Task ReleaseBestEffortAsync(Reservation reservation)
    {
        try
        {
            await reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to release the migration reservation on partition {PartitionId}", reservation.PartitionId);
        }
    }
}
