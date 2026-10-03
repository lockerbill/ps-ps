using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Reference-mode deduplication (DS §8.3, FS §8.1): the bookkeeping that lets several nodes share
/// one physical object.
///
/// <para>The <b>holder rule</b> (DS §3.3): a blob's object always sits at its holder node's location — the
/// mirrored path for a live node, the <c>.psps-trash/&lt;nodeId&gt;/</c> slot for a trashed one — and exactly
/// one node per blob is <c>is_canonical</c>. Adding a reference is therefore pure index work; removing one is
/// not, because dropping the holder has to move the object to whichever reference takes over. Holder
/// selection is deterministic (<see cref="SelectHolder"/>), so the same removal always promotes the same
/// reference.</para>
///
/// <para>Since M6 this service no longer sees deletes: <see cref="TrashService"/> owns them, and
/// <see cref="RemoveReferenceAsync"/> is reached only by a PURGE (a trashed node leaving the trash for good)
/// or by <c>permanent: true</c>. That is why it accepts trashed nodes and why its last-reference branch is
/// one of the provider deletes FS §7 enumerates.</para>
///
/// <para>Every provider call happens OUTSIDE a transaction, and a failed move leaves the index exactly as it
/// was and rethrows: FS §8.1 wants a failed delete rather than a dangling reference.</para></summary>
public sealed class BlobService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    JobService jobs,
    BlobLocks blobLocks,
    ILogger<BlobService> log) : IDedupPolicy
{
    private const string DefaultContentType = "application/octet-stream";

    public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
        // The repository already restricts the match to a live canonical holder on an active|readonly
        // partition (DS §8.3), which is exactly the reusability rule.
        blobs.FindLiveAsync(sha256, size, ct);

    /// <summary>DS §8.3 holder selection, deterministic: the LIVE node with the lexicographically smallest
    /// path; if there is none, the trashed node with the smallest <c>trashed_at</c>, ties broken by id.
    /// <paramref name="candidates"/> must already exclude the node being removed or trashed.</summary>
    public static Node? SelectHolder(IEnumerable<Node> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var all = candidates as IReadOnlyList<Node> ?? [.. candidates];

        var live = all
            .Where(n => n.State == NodeState.Live)
            .OrderBy(n => n.Path, StringComparer.Ordinal)
            .FirstOrDefault();

        return live ?? all
            .OrderBy(n => n.TrashedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>Creates a non-canonical node at <paramref name="path"/> pointing at
    /// <paramref name="blob"/> and bumps its reference count, in one transaction. Nothing is written to any
    /// provider and the blob's partition keeps its <c>used_bytes</c> — the bytes were counted when the
    /// canonical node was created.
    ///
    /// <para>The parent folder must already exist: every caller runs
    /// <see cref="NamespaceService.EnsureFolderAsync"/> first, outside this transaction, because creating it
    /// here would widen the transaction for no benefit.</para>
    ///
    /// <para>The caller found <paramref name="blob"/> reusable because a LIVE node held it, but that holder
    /// can be trashed before this runs. So the decision is taken again under the blob's
    /// <see cref="BlobLocks"/> entry, from a fresh read: while the holder is live the new node is a plain
    /// reference as above; once it is trashed the new node is the only live one and becomes the holder — the
    /// object comes out of the old holder's trash slot onto <paramref name="path"/> exactly as a restore
    /// would bring it back (DS §8.3 (d)), and the old holder stays trashed without an object of its own. A
    /// blob that is gone altogether (its last reference purged meanwhile) is a
    /// <see cref="ConflictException"/>: there is nothing left to reference.</para></summary>
    public async Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(meta);

        Node node;
        using (await blobLocks.AcquireAsync(blob.Id, ct).ConfigureAwait(false))
        {
            var current = await blobs.GetByIdAsync(blob.Id, ct).ConfigureAwait(false)
                ?? throw new ConflictException($"The content '{path}' was to reference has been deleted; retry the operation.");
            var holder = await nodes.GetByIdAsync(current.HolderNodeId, ct).ConfigureAwait(false);

            node = holder is { State: NodeState.Live }
                ? await AddPlainReferenceAsync(current, path, meta, ct).ConfigureAwait(false)
                : await AddRevivingReferenceAsync(current, holder, path, meta, ct).ConfigureAwait(false);

            blob.RefCount = current.RefCount;
            blob.ProviderRef = current.ProviderRef;
            blob.ProviderHash = current.ProviderHash;
            blob.ProviderHashKind = current.ProviderHashKind;
            blob.HolderNodeId = current.HolderNodeId;
        }

        log.LogInformation(
            "Added a reference to blob {BlobId} at {Path}; reference count is now {RefCount}",
            blob.Id,
            path,
            blob.RefCount);

        return node;
    }

    private async Task<Node> AddPlainReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        var node = await NewReferenceNodeAsync(blob, path, meta, canonical: false, ct).ConfigureAwait(false);

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await nodes.AddAsync(node, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, 1, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);
        return node;
    }

    /// <summary>The trashed-holder half of <see cref="AddReferenceAsync"/>: DS §8.3 (d) with a brand-new node
    /// as the restored one. Move first (the parent folder is ensured on the provider, as a restore does),
    /// then one transaction adds the node as canonical, repoints the blob and strips the old holder of its
    /// object; the old holder's sidecar goes last, best effort.</summary>
    private async Task<Node> AddRevivingReferenceAsync(Blob blob, Node? oldHolder, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        if (oldHolder is null || partition is null || partition.State is not (PartitionState.Active or PartitionState.ReadOnly))
        {
            throw new PartitionUnavailableException(
                partition?.Name ?? "(removed)",
                $"The content '{path}' was to reference is in the trash on a partition that cannot be read right now.");
        }

        var node = await NewReferenceNodeAsync(blob, path, meta, canonical: true, ct).ConfigureAwait(false);
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        await adapter.EnsureFolderAsync(path.Parent.ToProviderPath(), ct).ConfigureAwait(false);

        var oldHolderHadSidecar = oldHolder.TrashProviderRef is not null;

        await MoveHolderAsync(
            blob,
            partition,
            LocationOf(oldHolder),
            path.ToProviderPath(),
            path,
            node.Id,
            afterMove: null,
            async innerCt =>
            {
                // FK-safe order: the node the blob is about to name as holder exists first.
                await nodes.AddAsync(node, innerCt).ConfigureAwait(false);
                await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, 1, innerCt).ConfigureAwait(false);

                oldHolder.IsCanonical = false;
                oldHolder.TrashProviderRef = null;
                oldHolder.UpdatedAt = node.CreatedAt;
                await nodes.UpdateAsync(oldHolder, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (oldHolderHadSidecar)
        {
            await DeleteSidecarBestEffortAsync(adapter, oldHolder.Id).ConfigureAwait(false);
        }

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Blob {BlobId}'s holder {OldHolderId} was trashed before a new reference committed; the object moved out of its trash slot and {NodeId} holds it",
            blob.Id,
            oldHolder.Id,
            node.Id);

        return node;
    }

    private async Task<Node> NewReferenceNodeAsync(Blob blob, VirtualPath path, NodeMeta meta, bool canonical, CancellationToken ct)
    {
        var parent = path.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(path.Parent, ct).ConfigureAwait(false);
        if (parent is null && !path.Parent.IsRoot)
        {
            throw new NotFoundException($"'{path.Parent}' does not exist.");
        }

        var now = clock.UtcNow;
        return new Node
        {
            Id = Id.New(Id.Node),
            ParentId = parent?.Id,
            Name = path.Name,
            Kind = NodeKind.File,
            Path = path.Value,
            State = NodeState.Live,
            Size = blob.Size,
            ContentType = meta.ContentType ?? DefaultContentType,
            Mtime = meta.Mtime ?? now,
            CreatedAt = now,
            UpdatedAt = now,
            BlobId = blob.Id,
            IsCanonical = canonical,
            UserMetaJson = meta.UserMeta is null ? null : JsonSerializer.Serialize(meta.UserMeta),
        };
    }

    /// <summary>Drops one node's reference to <paramref name="blob"/> for good — the PURGE half of DS §8.3/§8.4
    /// and what <c>permanent: true</c> does to a live node. The node's row goes; nothing is trashed. Four
    /// outcomes, by what is left:
    ///
    /// <list type="bullet">
    /// <item><b>Last reference</b> — the object (and, if the node was a trashed holder, its sidecar) is
    /// deleted from the provider, then the blob row, the node row and the partition's <c>used_bytes</c> go in
    /// one transaction. Object first, index second, so a provider that refuses the delete fails the whole
    /// operation rather than orphaning the object. This is the FS §7 "purge / permanent delete of a last
    /// reference" bullet.</item>
    /// <item><b>A plain reference</b> — index only: the node row goes and the count drops. The object belongs
    /// to the holder and is never touched.</item>
    /// <item><b>The holder while LIVE references remain</b> — the object moves to the smallest-path live
    /// reference first (DS §8.3 (a)); only if that succeeds does one transaction flip <c>is_canonical</c>,
    /// repoint <c>provider_ref</c>/<c>holder_node_id</c>, delete the node row and drop the count.</item>
    /// <item><b>The holder while only TRASHED references remain</b> — DS §8.3 (e): the object and its sidecar
    /// move to the next holder's trash slot, and the same transaction follows.</item>
    /// </list>
    ///
    /// <para>A failed move is compensated by moving the object back and rethrows.</para>
    ///
    /// <para>The whole decision runs under the blob's <see cref="BlobLocks"/> entry, from fresh reads of the
    /// node and the blob: a trash, restore or purge of a node on the same blob may have committed since the
    /// caller read them. A node whose row has gone in the meantime has nothing left to remove; one that is no
    /// longer in the state the caller saw (or no longer on this blob) is a <see cref="NotFoundException"/>,
    /// never a removal decided from the new state.</para></summary>
    public async Task RemoveReferenceAsync(Blob blob, Node node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(node);

        using (await blobLocks.AcquireAsync(blob.Id, ct).ConfigureAwait(false))
        {
            var currentNode = await nodes.GetByIdAsync(node.Id, ct).ConfigureAwait(false);
            if (currentNode is null)
            {
                log.LogInformation("Node {NodeId} was removed while waiting for blob {BlobId}; nothing left to remove", node.Id, blob.Id);
                return;
            }

            // The caller decided from a node in this state (a purge: trashed; `permanent: true`: live). A
            // restore or a trash may have moved it on since, and acting on the new state would be a different
            // operation — a purge that found the node restored would delete a LIVE file's object (FS §7).
            if (currentNode.State != node.State)
            {
                throw new NotFoundException(
                    $"'{node.TrashOriginalPath ?? node.Path}' is no longer {(node.State == NodeState.Trashed ? "in the trash" : "live")}.");
            }

            // A node that stopped referencing this blob (its partition was force-removed, FS §4.2) has nothing
            // of it left to drop. NotFound, not Conflict, so a purge sweep skips it like any vanished entry.
            var currentBlob = await blobs.GetByIdAsync(blob.Id, ct).ConfigureAwait(false);
            if (currentBlob is null || !string.Equals(currentNode.BlobId, blob.Id, StringComparison.Ordinal))
            {
                throw new NotFoundException($"'{currentNode.Path}' no longer references the content it was asked to drop.");
            }

            await RemoveLockedReferenceAsync(currentBlob, currentNode, ct).ConfigureAwait(false);
            blob.RefCount = currentBlob.RefCount;
        }
    }

    /// <summary>Holds the blob's lock and the fresh rows <see cref="RemoveReferenceAsync"/> just read.</summary>
    private async Task RemoveLockedReferenceAsync(Blob blob, Node node, CancellationToken ct)
    {
        var survivors = (await nodes.ListByBlobAsync(blob.Id, ct).ConfigureAwait(false))
            .Where(n => !string.Equals(n.Id, node.Id, StringComparison.Ordinal))
            .ToList();

        if (survivors.Count == 0)
        {
            await DeleteLastReferenceAsync(blob, node, ct).ConfigureAwait(false);
            return;
        }

        // The holder is the node the object physically sits under; `is_canonical` is the same fact seen from
        // the node side for a live node. Both are checked so a row that has drifted still promotes rather
        // than silently leaving the object under a location that no longer exists.
        var isHolder = node.IsCanonical || string.Equals(blob.HolderNodeId, node.Id, StringComparison.Ordinal);
        if (!isHolder)
        {
            await DropPlainReferenceAsync(blob, node, ct).ConfigureAwait(false);
            return;
        }

        var newHolder = SelectHolder(survivors)!;
        if (newHolder.State == NodeState.Live)
        {
            await PromoteAsync(blob, node, newHolder, ct).ConfigureAwait(false);
            return;
        }

        await RehomeToTrashSlotAsync(blob, node, newHolder, ct).ConfigureAwait(false);
    }

    /// <summary>The blob's holder-decision lock (<see cref="BlobLocks"/>), for <see cref="TrashService"/>,
    /// whose trash makes the same decision <see cref="RemoveReferenceAsync"/> does.</summary>
    internal ValueTask<IDisposable> LockBlobAsync(string blobId, CancellationToken ct) => blobLocks.AcquireAsync(blobId, ct);

    /// <summary>DS §8.3's move-then-commit template, and the only place in Core that moves a blob's object
    /// between holders: the object moves on the provider FIRST, outside every transaction, then
    /// <paramref name="commit"/> runs as one transaction with <paramref name="blob"/> already repointed at
    /// the new location and at <paramref name="newHolderNodeId"/>. A failure anywhere after the move — the
    /// optional <paramref name="afterMove"/> side effect (a sidecar write) or the commit itself — restores the
    /// caller's blob snapshot and moves the object back to <paramref name="from"/>, then rethrows the original
    /// exception.
    ///
    /// <para><paramref name="targetLivePath"/> is the destination as a LIVE virtual path, or null when the
    /// object is going into a trash slot (which no job ever locks). When it is set, a queued or running job
    /// holding a lock there refuses the whole operation before anything is moved (FS §3.3): every re-homing
    /// that lands on a live path — promoting on a purge, promoting on a trash (DS §8.3 (a)), restoring out of
    /// a slot — writes to a path a <c>folder-move</c> may be rewriting to the same place, and one of the two
    /// <c>MoveAsync</c> calls would then find no source. A job's own handler is exempt from its own
    /// locks.</para></summary>
    internal async Task MoveHolderAsync(
        Blob blob,
        Partition partition,
        ProviderPath from,
        ProviderPath to,
        VirtualPath? targetLivePath,
        string newHolderNodeId,
        Func<IStorageAdapter, CancellationToken, Task>? afterMove,
        Func<CancellationToken, Task> commit,
        CancellationToken ct)
    {
        if (targetLivePath is { } target)
        {
            await jobs.EnsureNotLockedAsync(target, ct).ConfigureAwait(false);
        }

        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        // Outside every transaction, and BEFORE any index write: if the provider refuses, nothing has
        // changed and the caller's operation fails as a whole (FS §8.1 — better a failed delete than a
        // dangling reference).
        var moved = await adapter.MoveAsync(new ProviderRef(blob.ProviderRef), to, ct).ConfigureAwait(false);

        var originalRef = blob.ProviderRef;
        var originalHash = blob.ProviderHash;
        var originalHashKind = blob.ProviderHashKind;
        var originalHolder = blob.HolderNodeId;

        try
        {
            if (afterMove is not null)
            {
                await afterMove(adapter, ct).ConfigureAwait(false);
            }

            blob.ProviderRef = moved.Ref.Json;
            // The move can rewrite the object on the provider (S3's CopyObject collapses a multipart object),
            // so the scrub's comparison value follows it into the same transaction that repoints provider_ref.
            moved.ApplyTo(blob);
            blob.HolderNodeId = newHolderNodeId;

            await uow.RunInTransactionAsync(commit, ct).ConfigureAwait(false);
        }
        catch
        {
            // The object already moved but the index did not follow, so both locations are now wrong: put the
            // object back where the (unchanged) index says it is. Guarded — a failure here is genuinely
            // inconsistent and must be logged, but the caller still needs the ORIGINAL exception.
            blob.ProviderRef = originalRef;
            blob.ProviderHash = originalHash;
            blob.ProviderHashKind = originalHashKind;
            blob.HolderNodeId = originalHolder;

            try
            {
                await adapter.MoveAsync(moved.Ref, from, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception compensationEx)
            {
                log.LogError(
                    compensationEx,
                    "Re-homing blob {BlobId} to holder {NodeId} on partition {PartitionId} failed AND the object could not be moved back; it is unreachable at both locations and needs manual reconciliation",
                    blob.Id,
                    newHolderNodeId,
                    partition.Id);
            }

            throw;
        }
    }

    /// <summary>DS §8.3 case (e): the purged node is the holder and every remaining reference is trashed, so
    /// the object (and its sidecar) move into <paramref name="newHolder"/>'s own trash slot before the purged
    /// node's row goes.</summary>
    private async Task RehomeToTrashSlotAsync(Blob blob, Node node, Node newHolder, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        // The purged node is usually a trashed holder, so its object is in its own slot; a permanent delete
        // of the last LIVE reference while trashed ones remain reaches here too, and then it is still at the
        // mirrored path.
        var from = LocationOf(node);
        var to = TrashPaths.Object(newHolder.Id, NameOf(newHolder));
        var sidecar = SidecarFor(newHolder, blob, clock.UtcNow);

        await MoveHolderAsync(
            blob,
            partition,
            from,
            to,
            targetLivePath: null,
            newHolder.Id,
            (adapter, innerCt) => WriteSidecarAsync(adapter, newHolder.Id, sidecar, innerCt),
            async innerCt =>
            {
                // FK-safe order: the purged node stops referencing the blob, the blob stops naming it as
                // holder, and only then can the node row go.
                node.BlobId = null;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
                await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);

                newHolder.TrashProviderRef = blob.ProviderRef;
                newHolder.IsCanonical = true;
                await nodes.UpdateAsync(newHolder, innerCt).ConfigureAwait(false);

                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, -1, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Only once the index agrees: the purged node's own sidecar described an object that is no longer
        // there. Best effort — a stray sidecar is a job for M8's scrub, not a reason to fail a purge.
        if (node.TrashProviderRef is not null)
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            await DeleteSidecarBestEffortAsync(adapter, node.Id).ConfigureAwait(false);
            await DeleteEmptySlotBestEffortAsync(adapter, node.Id).ConfigureAwait(false);
        }

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Purged trashed node {NodeId}; blob {BlobId} now sits in the trash slot of {NewHolderId}",
            node.Id,
            blob.Id,
            newHolder.Id);
    }

    /// <summary>The sidecar document that belongs beside <paramref name="trashedNode"/>'s object in its trash
    /// slot (FS §7). Shared by every path that puts an object into a slot — a re-home on a purge, and M8's
    /// cross-partition migration of a trashed holder — so all of them write exactly the same fields.
    /// <paramref name="now"/> is only the fallback for a row whose <c>trashed_at</c> is somehow unset.</summary>
    internal static TrashSidecar SidecarFor(Node trashedNode, Blob blob, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(trashedNode);
        ArgumentNullException.ThrowIfNull(blob);

        return new TrashSidecar(
            trashedNode.TrashOriginalPath ?? trashedNode.Path,
            trashedNode.TrashReason ?? TrashReasons.Delete,
            trashedNode.TrashedAt ?? now,
            blob.Sha256,
            blob.Size);
    }

    /// <summary>Writes (or rewrites) a trash slot's sidecar. Public to <see cref="TrashService"/> so both
    /// halves of the trash write exactly the same document.</summary>
    internal static async Task WriteSidecarAsync(IStorageAdapter adapter, string nodeId, TrashSidecar sidecar, CancellationToken ct)
    {
        var bytes = sidecar.ToJsonBytes();
        using var stream = new MemoryStream(bytes, writable: false);
        await adapter.PutAsync(
                TrashPaths.Sidecar(nodeId),
                stream,
                bytes.Length,
                new PutOptions(TrashSidecar.ContentType, sidecar.TrashedAt),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Deletes a trash slot's sidecar, if it is still there. A <see cref="ProviderRef"/> is
    /// adapter-specific JSON and Core cannot spell one from a path, so the ref has to be read back with a
    /// <c>StatAsync</c> first — one extra request on a path that only runs during trash bookkeeping.
    /// Shared with <see cref="TrashService"/> so both halves delete exactly what
    /// <see cref="WriteSidecarAsync"/> wrote.</summary>
    internal static async Task DeleteSidecarAsync(IStorageAdapter adapter, string nodeId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var info = await adapter.StatAsync(TrashPaths.Sidecar(nodeId), ct).ConfigureAwait(false);
        if (info is not null)
        {
            await adapter.DeleteAsync(info.Ref, ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteSidecarBestEffortAsync(IStorageAdapter adapter, string nodeId)
    {
        try
        {
            await DeleteSidecarAsync(adapter, nodeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to delete the trash sidecar of node {NodeId}", nodeId);
        }
    }

    /// <summary>Offers a now-empty trash slot for removal, so a purged entry leaves nothing behind in the
    /// provider's own UI (FS §7, carried from the M7 close-out). This is a FOLDER removal, not an object
    /// delete: the adapter takes it only when nothing is under the prefix, which is why it does not belong on
    /// FS §7's list of paths that delete provider content. Best effort by contract — a leftover empty
    /// directory is untidy, never a reason to fail a purge that has already committed.
    ///
    /// <para>Called after the object and the sidecar have gone, in that order, or the adapter would find the
    /// slot occupied and leave it exactly where the old behaviour left it.</para></summary>
    private async Task DeleteEmptySlotBestEffortAsync(IStorageAdapter adapter, string nodeId)
    {
        try
        {
            await adapter.DeleteFolderIfEmptyAsync(TrashPaths.Slot(nodeId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to remove the emptied trash slot of node {NodeId}", nodeId);
        }
    }

    private async Task DeleteLastReferenceAsync(Blob blob, Node node, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        var adapter = partition is null ? null : await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        var objectRef = new ProviderRef(blob.ProviderRef);

        // FS §7: "trash purge and permanent delete of a last reference". Object first, index second, so a
        // provider that refuses fails the whole operation and the index still describes real content. The
        // sidecar only exists when this node held the object in its own trash slot.
        if (adapter is not null)
        {
            await adapter.DeleteAsync(objectRef, ct).ConfigureAwait(false);

            if (node.TrashProviderRef is not null)
            {
                await DeleteSidecarBestEffortAsync(adapter, node.Id).ConfigureAwait(false);
                await DeleteEmptySlotBestEffortAsync(adapter, node.Id).ConfigureAwait(false);
            }
        }

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // FK-safe order (nodes.blob_id -> blobs.id, blobs.holder_node_id -> nodes.id): break the
                // node's reference, drop the blob row, then the node row it used to hold.
                node.BlobId = null;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
                await blobs.DeleteAsync(blob.Id, innerCt).ConfigureAwait(false);
                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);

                if (partition is not null)
                {
                    await partitions.AdjustUsedBytesAsync(partition.Id, -blob.Size, innerCt).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Removed the last reference to blob {BlobId} from node {NodeId}; {ObjectOutcome}",
            blob.Id,
            node.Id,
            partition is null ? "its partition is gone, so the object was left in place" : "the object was deleted");
    }

    private async Task DropPlainReferenceAsync(Blob blob, Node node, CancellationToken ct)
    {
        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, -1, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Removed node {NodeId}'s reference to blob {BlobId}; reference count is now {RefCount} and the object was not touched",
            node.Id,
            blob.Id,
            blob.RefCount);
    }

    private async Task PromoteAsync(Blob blob, Node node, Node newCanonical, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        // Where the object came from, as a PATH the adapter can move back to: `provider_ref` is
        // adapter-specific JSON (a Drive file id, say), not necessarily a location. The holder rule says the
        // object is at the removed node's own location, which is exactly what a move back needs.
        var from = LocationOf(node);
        var target = VirtualPath.Parse(newCanonical.Path);
        var to = target.ToProviderPath();
        var now = clock.UtcNow;

        // A promote WRITES to a live node's path, and that path can be anywhere in the tree — it is wherever
        // a dedup reference happens to live, not under whatever the caller is deleting. MoveHolderAsync takes
        // the job-lock check for it.
        await MoveHolderAsync(
            blob,
            partition,
            from,
            to,
            target,
            newCanonical.Id,
            afterMove: null,
            async innerCt =>
            {
                // FK-safe order: the removed node stops referencing the blob, the blob stops naming it as
                // holder, and only then can the node row go.
                node.BlobId = null;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
                await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);

                newCanonical.IsCanonical = true;
                newCanonical.UpdatedAt = now;
                await nodes.UpdateAsync(newCanonical, innerCt).ConfigureAwait(false);

                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, -1, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Promoted {NewCanonical} to canonical for blob {BlobId} after removing node {NodeId}; the object moved with it",
            newCanonical.Path,
            blob.Id,
            node.Id);
    }

    /// <summary>Where a node's object physically sits: its mirrored path while live, its trash slot once
    /// trashed (DS §3.3 holder rule).</summary>
    internal static ProviderPath LocationOf(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return node.State == NodeState.Trashed
            ? TrashPaths.Object(node.Id, NameOf(node))
            : VirtualPath.Parse(node.Path).ToProviderPath();
    }

    internal static string NameOf(Node node) => VirtualPath.Parse(node.TrashOriginalPath ?? node.Path).Name;

    /// <summary>Reads <c>ref_count</c> back after a narrow UPDATE so the caller's snapshot — which is what the
    /// API renders as <c>refCount</c> — reports the committed value rather than a stale one.</summary>
    private async Task RefreshRefCountAsync(Blob blob, CancellationToken ct)
    {
        var stored = await blobs.GetByIdAsync(blob.Id, ct).ConfigureAwait(false);
        if (stored is not null)
        {
            blob.RefCount = stored.RefCount;
        }
    }
}
