using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>DS §6.1 steps 7-10, shared by the single-shot pipeline (<see cref="UploadService"/>) and by
/// resumable/multipart sessions (<see cref="UploadSessionService"/>). By the time this runs the content is
/// already complete on the provider under a temp name and its SHA-256/MD5 are known, so every remaining
/// decision is about the index:
///
/// <list type="number">
/// <item>(7) the live node at the path already references a blob with the same <c>(sha256, size)</c> — the
/// upload was a no-op, so the temp object goes away and only the node's metadata changes;</item>
/// <item>(8) a different live node at the path is overwritten: it is TRASHED (FS §7, DS §8.3) — its object
/// moves into <c>.psps-trash/</c> or is promoted to another live reference — BEFORE the new object is moved
/// into place, so a failure at the commit seam can never destroy the previous content;</item>
/// <item>(9) dedup: an existing blob with the same content means the new copy is dropped and the node becomes
/// a reference to it (<see cref="IDedupPolicy"/>);</item>
/// <item>(10) otherwise the temp object is moved into place and the blob + node + <c>used_bytes</c> +
/// reservation release all commit in one transaction.</item>
/// </list></summary>
public sealed class UploadCommitter(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IUnitOfWork uow,
    IClock clock,
    NamespaceService namespaceService,
    ReservationService reservations,
    UploadPreparer preparer,
    IDedupPolicy dedup,
    TrashService trash,
    IPspsSettings settings,
    ILogger<UploadCommitter> log)
{
    private const string DefaultContentType = "application/octet-stream";

    public async Task<PutOutcome> CommitAsync(CommitInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var path = input.Path;

        // Idempotent, and the parent may have been created (or re-created) since the caller's own check —
        // a resumable session can be hours old by the time it completes.
        var parentNode = await namespaceService.EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);
        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);

        if (existing is not null)
        {
            if (existing.Kind == NodeKind.Folder)
            {
                await DiscardAsync(input).ConfigureAwait(false);
                throw new ConflictException($"'{path}' is a folder.");
            }

            if (input.FailIfExists)
            {
                await DiscardAsync(input).ConfigureAwait(false);
                throw new PreconditionFailedException($"'{path}' already exists.");
            }
        }

        Blob? oldBlob = null;
        Partition? oldPartition = null;
        if (existing?.BlobId is not null)
        {
            oldBlob = await blobs.GetByIdAsync(existing.BlobId, ct).ConfigureAwait(false);
            if (oldBlob is not null)
            {
                oldPartition = await partitions.GetByIdAsync(oldBlob.PartitionId, ct).ConfigureAwait(false);
            }
        }

        // Step 7: the bytes already at this path are the bytes just uploaded. Nothing physical changes.
        if (oldBlob is not null &&
            oldBlob.Size == input.Size &&
            string.Equals(oldBlob.Sha256, input.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return await CommitSameContentAsync(input, existing!, oldBlob, oldPartition, ct).ConfigureAwait(false);
        }

        // Step 9: an existing blob elsewhere already holds this content, so the copy just uploaded is dropped
        // and the node becomes a reference to it. An overwrite goes through the same path — the old node's
        // own reference is removed first (which may promote its object to another reference's path).
        if (string.Equals(settings.Current.Dedup.Mode, DedupPolicySelector.ReferenceMode, StringComparison.OrdinalIgnoreCase))
        {
            var reusable = await dedup.FindReusableAsync(input.Sha256, input.Size, ct).ConfigureAwait(false);
            if (reusable is not null)
            {
                return await CommitReferenceAsync(input, existing, reusable, ct).ConfigureAwait(false);
            }
        }

        // Step 8: the node already at the path goes to the trash BEFORE anything new is committed (FS §7).
        // That is also what frees the provider location the move in step 10 is about to take, so the old
        // content is never overwritten in place and the upload then commits as a brand-new node.
        var overwrote = existing is not null;
        if (existing is not null)
        {
            await trash.TrashFileAsync(existing, TrashReasons.Overwrite, ct).ConfigureAwait(false);
        }

        return await CommitNewObjectAsync(input, parentNode, overwrote, ct).ConfigureAwait(false);
    }

    /// <summary>Step 7: delete the temp object, give the reservation back and update only the node's
    /// metadata. The response is a 200 (nothing was created) and the blob/partition reported are the ones
    /// that were already there — the upload partition this went to is irrelevant now.</summary>
    private async Task<PutOutcome> CommitSameContentAsync(CommitInput input, Node existing, Blob blob, Partition? blobPartition, CancellationToken ct)
    {
        await DiscardAsync(input).ConfigureAwait(false);

        var now = clock.UtcNow;
        existing.ContentType = input.ContentType ?? existing.ContentType;
        existing.Mtime = input.Mtime ?? now;
        if (input.UserMeta is not null)
        {
            existing.UserMetaJson = SerializeUserMeta(input.UserMeta);
        }

        existing.UpdatedAt = now;
        await nodes.UpdateAsync(existing, ct).ConfigureAwait(false);

        return new PutOutcome(new NodeInfo(existing, blob, blobPartition), Created: false);
    }

    /// <summary>Step 9: the content already exists on a usable partition, so the freshly uploaded copy is
    /// dropped and the node becomes a reference to the existing blob. The upload partition's
    /// <c>used_bytes</c> is untouched — the reservation is simply released.
    ///
    /// <para>Overwrite (step 8 seen from here): the node already at the path is trashed first (FS §7), which
    /// may promote its object to another live reference or move it into a trash slot, and the new reference
    /// is created afterwards. Step 7 has already ruled out the case where the old node references this very
    /// blob, so the trash can never take away the object the new reference needs.</para></summary>
    private async Task<PutOutcome> CommitReferenceAsync(CommitInput input, Node? existing, Blob reusable, CancellationToken ct)
    {
        await DiscardAsync(input).ConfigureAwait(false);

        if (existing is not null)
        {
            await trash.TrashFileAsync(existing, TrashReasons.Overwrite, ct).ConfigureAwait(false);
        }

        var node = await dedup.AddReferenceAsync(reusable, input.Path, input.Meta, ct).ConfigureAwait(false);
        var blobPartition = await partitions.GetByIdAsync(reusable.PartitionId, ct).ConfigureAwait(false);

        log.LogInformation(
            "Deduplicated upload of {Path}: referencing existing blob {BlobId} instead of keeping the new copy",
            input.Path,
            reusable.Id);

        return new PutOutcome(new NodeInfo(node, reusable, blobPartition), Created: existing is null);
    }

    /// <summary>Step 10: move the temp object into place, then commit the blob, the node, the partition's
    /// <c>used_bytes</c> and the reservation release in one transaction. Whatever used to be at the path is
    /// already in the trash by now (step 8), so this only ever CREATES a node — and the object it moves into
    /// place is brand new, which is what lets a failed commit delete it.</summary>
    private async Task<PutOutcome> CommitNewObjectAsync(
        CommitInput input,
        Node parentNode,
        bool overwrote,
        CancellationToken ct)
    {
        var path = input.Path;
        var partition = input.Partition;
        var adapter = input.Adapter;

        TransferResult moved;
        try
        {
            moved = await adapter.MoveAsync(input.TempResult.Ref, path.ToProviderPath(), ct).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            // The move never completed, so the content is still (or never was) at the temp path. The
            // partition gets the same bookkeeping a failed prepare would have given it — without this a
            // partition whose credentials expired mid-upload would keep being chosen (M2 final review).
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, input.TempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(input.Reservation).ConfigureAwait(false);
            await preparer.RecordFailureAsync(partition, ex, ct).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, input.TempPath).ConfigureAwait(false);
            await preparer.ReleaseBestEffortAsync(input.Reservation).ConfigureAwait(false);
            throw;
        }

        var now = clock.UtcNow;
        var nodeId = Id.New(Id.Node);
        var contentType = input.ContentType ?? DefaultContentType;
        var userMetaJson = input.UserMeta is null ? null : SerializeUserMeta(input.UserMeta);

        var newBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = input.Sha256,
            Md5 = input.Md5,
            Size = input.Size,
            ETag = input.ETag,
            // Verbatim from the adapter (ADR-0016) — never inferred from which hash fields are populated.
            // The put's values are only the FALLBACK: the move above may have rewritten the object (S3's
            // CopyObject collapses the multipart temp object into a single part), and TransferHash.ApplyTo
            // below overwrites them with what that move reported.
            ProviderHashKind = input.TempResult.ProviderHashKind,
            ProviderHash = input.TempResult.ProviderHash,
            PartitionId = partition.Id,
            ProviderRef = moved.Ref.Json,
            HolderNodeId = nodeId,
            RefCount = 1,
            CreatedAt = now,
        };

        moved.ApplyTo(newBlob);

        Node? createdNode = null;

        try
        {
            await uow.RunInTransactionAsync(
                async innerCt =>
                {
                    // FK-safe write order (nodes.blob_id -> blobs.id and blobs.holder_node_id -> nodes.id are
                    // both non-deferrable RESTRICT FKs): the node must exist with BlobId = null before the new
                    // blob can name it as holder, and only then can the node's BlobId be pointed at the blob.
                    createdNode = new Node
                    {
                        Id = nodeId,
                        ParentId = parentNode.Id,
                        Name = path.Name,
                        Kind = NodeKind.File,
                        Path = path.Value,
                        State = NodeState.Live,
                        Size = input.Size,
                        ContentType = contentType,
                        Mtime = input.Mtime ?? now,
                        CreatedAt = now,
                        UpdatedAt = now,
                        BlobId = null,
                        IsCanonical = true,
                        UserMetaJson = userMetaJson,
                    };
                    await nodes.AddAsync(createdNode, innerCt).ConfigureAwait(false);

                    await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);

                    createdNode.BlobId = newBlob.Id;
                    await nodes.UpdateAsync(createdNode, innerCt).ConfigureAwait(false);

                    await partitions.AdjustUsedBytesAsync(partition.Id, input.Size, innerCt).ConfigureAwait(false);

                    // FS §5.4 step 7: the reservation goes away in the same transaction that turns the space
                    // it was holding into used_bytes, so the partition's free space never dips or jumps
                    // between the two writes.
                    if (input.Reservation is { } reservation)
                    {
                        await reservations.ReleaseAsync(reservation, innerCt).ConfigureAwait(false);
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch
        {
            // The object already moved into place at `path`'s provider location before the index commit
            // failed, and the (rolled-back) index has no row for it at all — whatever used to be at this path
            // is in the TRASH, under a different name, with its own row. So this object is a brand-new orphan
            // and deleting it destroys nothing: FS §7's "cleaning up a brand-new object whose index commit
            // failed after it had already been moved to its final path".
            try
            {
                await adapter.DeleteAsync(moved.Ref, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanupEx)
            {
                log.LogWarning(cleanupEx, "Failed to clean up the orphaned object at {Path} after a failed upload commit", path);
            }

            await preparer.ReleaseBestEffortAsync(input.Reservation).ConfigureAwait(false);
            throw;
        }

        // `overwrote` rather than `createdNode is null`: the node this upload created is always new, but an
        // upload that replaced a previous one must still say 200 (replaced), not 201 (created).
        return new PutOutcome(new NodeInfo(createdNode!, newBlob, partition), Created: !overwrote);
    }

    /// <summary>The freshly uploaded copy is not needed (steps 7 and 9, and the pre-commit conflict checks):
    /// drop the temp object and give the reserved space back. Both are best effort — the upload-cleanup job
    /// sweeps orphaned <c>.psps-upload-*</c> objects and startup reconciliation drops stale reservations.</summary>
    private async Task DiscardAsync(CommitInput input)
    {
        await TempObjectCleanup.DeleteBestEffortAsync(input.Adapter, input.TempPath).ConfigureAwait(false);
        await preparer.ReleaseBestEffortAsync(input.Reservation).ConfigureAwait(false);
    }

    private static string SerializeUserMeta(IReadOnlyDictionary<string, string> userMeta) =>
        JsonSerializer.Serialize(userMeta);
}
