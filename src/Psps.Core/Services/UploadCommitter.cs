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
/// <item>(8) a different live node at the path is overwritten (M1 rule: same-partition moves replace the
/// object atomically, a cross-partition overwrite deletes the old object AFTER the index commit; M6 turns
/// this into a trash move);</item>
/// <item>(9) dedup: an existing blob with the same content means the new copy is dropped and the node becomes
/// a reference to it (<see cref="IDedupPolicy"/>);</item>
/// <item>(10) otherwise the temp object is moved into place and the blob + node + <c>used_bytes</c> +
/// reservation release all commit in one transaction.</item>
/// </list></summary>
public sealed class UploadCommitter(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    NamespaceService namespaceService,
    ReservationService reservations,
    UploadPreparer preparer,
    IDedupPolicy dedup,
    BlobService blobService,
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
                return await CommitReferenceAsync(input, existing, oldBlob, reusable, ct).ConfigureAwait(false);
            }
        }

        // An overwrite whose old blob is ALSO referenced by other live nodes cannot take step 10's inline
        // purge: deleting that blob row would strand the other references. Dropping this one is a reference
        // removal — an adapter move when the overwritten node was the canonical one — so it happens here,
        // before the commit and outside every transaction, and the upload then commits as a brand-new node.
        var overwrote = existing is not null;
        if (existing is not null && oldBlob is not null && await HasOtherLiveReferencesAsync(oldBlob, existing, ct).ConfigureAwait(false))
        {
            await blobService.RemoveReferenceAsync(oldBlob, existing, ct).ConfigureAwait(false);
            existing = null;
            oldBlob = null;
            oldPartition = null;
        }

        return await CommitNewObjectAsync(input, parentNode, existing, oldBlob, oldPartition, overwrote, ct).ConfigureAwait(false);
    }

    private async Task<bool> HasOtherLiveReferencesAsync(Blob blob, Node node, CancellationToken ct)
    {
        var live = await nodes.ListLiveByBlobAsync(blob.Id, ct).ConfigureAwait(false);
        return live.Any(n => !string.Equals(n.Id, node.Id, StringComparison.Ordinal));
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
    /// <para>Overwrite (step 8 seen from here): the node already at the path loses its own reference, and the
    /// new reference is created in the SAME transaction (replace-then-remove), so the path is never
    /// momentarily empty and a failure before the commit leaves the old node and its content untouched. Any
    /// promotion the removal needs still moves the object first, outside the transaction; a last reference's
    /// object is deleted only after the commit. Step 7 has already ruled out the case where the old node
    /// references this very blob, so the removal can never take away the object the new reference needs.</para></summary>
    private async Task<PutOutcome> CommitReferenceAsync(CommitInput input, Node? existing, Blob? oldBlob, Blob reusable, CancellationToken ct)
    {
        await DiscardAsync(input).ConfigureAwait(false);

        Node? node;

        if (existing is null)
        {
            node = await dedup.AddReferenceAsync(reusable, input.Path, input.Meta, ct).ConfigureAwait(false);
        }
        else
        {
            Node? created = null;
            Func<CancellationToken, Task> add = async innerCt =>
                created = await dedup.AddReferenceAsync(reusable, input.Path, input.Meta, innerCt).ConfigureAwait(false);

            if (oldBlob is not null)
            {
                await blobService.RemoveReferenceAsync(oldBlob, existing, add, ct).ConfigureAwait(false);
            }
            else
            {
                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        await nodes.DeleteAsync(existing.Id, innerCt).ConfigureAwait(false);
                        await add(innerCt).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }

            node = created!;
        }

        var blobPartition = await partitions.GetByIdAsync(reusable.PartitionId, ct).ConfigureAwait(false);

        log.LogInformation(
            "Deduplicated upload of {Path}: referencing existing blob {BlobId} instead of keeping the new copy",
            input.Path,
            reusable.Id);

        return new PutOutcome(new NodeInfo(node, reusable, blobPartition), Created: existing is null);
    }

    /// <summary>Step 10 (with step 8's overwrite handling): move the temp object into place, then commit the
    /// blob, the node, the partition's <c>used_bytes</c> and the reservation release in one transaction.</summary>
    private async Task<PutOutcome> CommitNewObjectAsync(
        CommitInput input,
        Node parentNode,
        Node? existing,
        Blob? oldBlob,
        Partition? oldPartition,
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
        var nodeId = existing?.Id ?? Id.New(Id.Node);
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
                    if (existing is not null)
                    {
                        if (existing.BlobId is not null)
                        {
                            existing.BlobId = null;
                            await nodes.UpdateAsync(existing, innerCt).ConfigureAwait(false);
                        }
                    }
                    else
                    {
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
                    }

                    await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);

                    if (oldBlob is not null)
                    {
                        await blobs.DeleteAsync(oldBlob.Id, innerCt).ConfigureAwait(false);
                        if (oldPartition is not null)
                        {
                            await partitions.AdjustUsedBytesAsync(oldPartition.Id, -oldBlob.Size, innerCt).ConfigureAwait(false);
                        }
                    }

                    var holderNode = existing ?? createdNode!;
                    holderNode.Size = input.Size;
                    holderNode.ContentType = contentType;
                    holderNode.Mtime = input.Mtime ?? now;
                    if (userMetaJson is not null)
                    {
                        holderNode.UserMetaJson = userMetaJson;
                    }

                    holderNode.BlobId = newBlob.Id;
                    holderNode.IsCanonical = true;
                    holderNode.UpdatedAt = now;
                    await nodes.UpdateAsync(holderNode, innerCt).ConfigureAwait(false);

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
        catch (Exception ex)
        {
            // The content already moved into place at `path`'s provider location before the index commit
            // failed. A brand-new file has no index row at all yet, so the object is a safe-to-delete orphan;
            // an overwrite's object now holds the NEW bytes at what the (rolled-back) index still thinks is
            // the OLD blob's location — deleting it would destroy data with no compensating benefit, so it
            // is left in place and logged loudly instead (there is no automated reconciliation for this yet;
            // a later milestone's integrity scrub is the eventual fix, not anything running today).
            if (existing is null)
            {
                try
                {
                    await adapter.DeleteAsync(moved.Ref, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    log.LogWarning(cleanupEx, "Failed to clean up the orphaned object at {Path} after a failed upload commit", path);
                }
            }
            else
            {
                log.LogError(ex, "Upload to {Path} moved new content into place but the index commit failed; object and index are inconsistent and need manual reconciliation", path);
            }

            await preparer.ReleaseBestEffortAsync(input.Reservation).ConfigureAwait(false);
            throw;
        }

        // Only now that the index commit succeeded do we touch the old object's provider. Same-partition
        // overwrites never get here (IStorageAdapter.MoveAsync above already replaced it atomically) — this
        // only fires for a cross-partition overwrite (PartitionOverride pointing somewhere new), where the
        // move only ever touched the destination partition and nothing else would ever clean up the old
        // object. Doing this before the commit would risk losing the old content if the move or the commit
        // then failed, while the rolled-back index still pointed at it.
        if (oldBlob is not null && oldPartition is not null && !string.Equals(oldPartition.Id, partition.Id, StringComparison.Ordinal))
        {
            try
            {
                var oldAdapter = await adapters.GetAsync(oldPartition, ct).ConfigureAwait(false);
                await oldAdapter.DeleteAsync(new ProviderRef(oldBlob.ProviderRef), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Best effort: the new content is already committed; a stray object on another partition is
                // a problem for a later milestone's integrity scrub to catch, not a reason to fail an
                // otherwise-successful upload.
                log.LogWarning(ex, "Failed to delete the old object on partition {Partition} during a cross-partition overwrite of {Path}", oldPartition.Name, path);
            }
        }

        var finalNode = existing ?? createdNode!;

        // `overwrote` rather than `existing is null`: a shared-blob overwrite already dropped its node above,
        // and the response must still say 200 (replaced), not 201 (created).
        return new PutOutcome(new NodeInfo(finalNode, newBlob, partition), Created: !overwrote);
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
