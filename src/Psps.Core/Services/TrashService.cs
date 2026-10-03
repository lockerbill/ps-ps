using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>The trash (FS §7, DS §8.4). Deleting a file, or overwriting one, moves the PREVIOUS content
/// here instead of deleting it from the provider; only a purge or an explicit <c>permanent: true</c> ever
/// reaches <c>IStorageAdapter.DeleteAsync</c>, and then through
/// <see cref="BlobService.RemoveReferenceAsync"/>.
///
/// <para>A trashed node keeps its row: <c>state = trashed</c>, <c>trash_original_path</c> (what the client
/// knew it as), <c>trash_reason</c>, <c>trashed_at</c>, and — only when the node holds the blob's physical
/// object — <c>trash_provider_ref</c>, the location under <c>.psps-trash/&lt;nodeId&gt;/</c>. Its
/// <c>parent_id</c> is cleared, because the folder rows above it are deleted the moment the folder is
/// deleted and <c>nodes.parent_id</c> is a RESTRICT foreign key; <c>path</c> is left as the snapshot it was
/// so a rescan can still see where the object came from.</para>
///
/// <para><b>Ordering, everywhere:</b> the physical move happens first, outside every transaction, and the
/// index transaction follows; a failure after the move puts the object back
/// (<see cref="BlobService.MoveHolderAsync"/>). That is what makes an overwrite crash-safe (FS §7): the
/// previous content is in the trash before the new object is committed, so a failure at the commit seam can
/// never destroy it.</para></summary>
public sealed class TrashService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    BlobService blobService,
    JobService jobs,
    IPspsSettings settings,
    ILogger<TrashService> log)
{
    private readonly CaseGuard _caseGuard = new(nodes, blobs, partitions, adapters, log);

    private const int PurgeBatchSize = 500;

    /// <summary>Where a trashed node's object sits, relative to the partition root.</summary>
    public static ProviderPath TrashSlot(Partition partition, Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return TrashPaths.Object(node.Id, BlobService.NameOf(node));
    }

    public static ProviderPath SidecarPath(Node node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return TrashPaths.Sidecar(node.Id);
    }

    /// <summary>Trashes one LIVE file node (FS §7), the operation behind every delete and every overwrite.
    /// Which of DS §8.3's cases it is depends on what else references the blob:
    ///
    /// <list type="bullet">
    /// <item>the node is a plain reference — index only, the object belongs to somebody else;</item>
    /// <item>(a) the node is the holder and LIVE references remain — the object moves to the new canonical
    /// node's path and the trashed node gets no <c>trash_provider_ref</c>;</item>
    /// <item>(b) the node is the holder and it was the last LIVE reference — the object moves to
    /// <c>.psps-trash/&lt;nodeId&gt;/&lt;name&gt;</c> beside a sidecar, and the node stays the holder.</item>
    /// </list>
    ///
    /// <para><c>ref_count</c> never changes here: a trashed node is still a reference, and only a purge drops
    /// one (DS §8.4). The partition's <c>used_bytes</c> is likewise untouched — trashed bytes still count
    /// (FS §7).</para>
    ///
    /// <para>Which case applies is decided under the blob's <see cref="BlobLocks"/> entry, from the node and
    /// the blob as they are NOW, not as the caller read them: the canonical holder and a reference to it can
    /// be deleted at the same moment, and each one's trash changes what the other has to do — the holder's
    /// promotes the reference, the reference's takes away the holder's successor. Re-reading under the lock
    /// makes the second of the two see the first one's commit. A node that left the live tree while it waited
    /// (a concurrent delete of the same file) is already where the caller wanted it, so that is no error.</para></summary>
    public async Task<TrashEntry> TrashFileAsync(Node fileNode, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileNode);
        ArgumentException.ThrowIfNullOrEmpty(reason);

        if (fileNode.Kind != NodeKind.File)
        {
            throw new ConflictException($"'{fileNode.Path}' is not a file.");
        }

        if (fileNode.State != NodeState.Live)
        {
            throw new ConflictException($"'{fileNode.Path}' is not live.");
        }

        // Lock the blob the node references NOW: the loop follows the node rather than trusting the id it was
        // handed (a force-removed partition clears it, DS §8.4).
        while (fileNode.BlobId is { } blobId)
        {
            using (await blobService.LockBlobAsync(blobId, ct).ConfigureAwait(false))
            {
                var current = await nodes.GetByIdAsync(fileNode.Id, ct).ConfigureAwait(false);
                if (current is null || current.State != NodeState.Live)
                {
                    log.LogInformation("Node {NodeId} left the live tree while its trash waited for blob {BlobId}; nothing to do", fileNode.Id, blobId);
                    return await ToEntryAsync(current ?? fileNode, ct).ConfigureAwait(false);
                }

                if (string.Equals(current.BlobId, blobId, StringComparison.Ordinal))
                {
                    return await TrashLiveFileAsync(current, reason, ct).ConfigureAwait(false);
                }

                fileNode = current;
            }
        }

        return await TrashLiveFileAsync(fileNode, reason, ct).ConfigureAwait(false);
    }

    /// <summary>The body of <see cref="TrashFileAsync"/>, on a node read under its blob's lock (or one with no
    /// blob, which nothing else can promote onto).</summary>
    private async Task<TrashEntry> TrashLiveFileAsync(Node fileNode, string reason, CancellationToken ct)
    {
        var blob = fileNode.BlobId is null ? null : await blobs.GetByIdAsync(fileNode.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null ? null : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        // No content of its own (or a blob/partition row that has already gone): there is nothing to move.
        if (blob is null || partition is null)
        {
            await uow.RunInTransactionAsync(innerCt => MarkTrashedAsync(fileNode, reason, now, null, innerCt), ct).ConfigureAwait(false);
            return new TrashEntry(fileNode, blob, partition);
        }

        var isHolder = fileNode.IsCanonical || string.Equals(blob.HolderNodeId, fileNode.Id, StringComparison.Ordinal);
        if (!isHolder)
        {
            await uow.RunInTransactionAsync(innerCt => MarkTrashedAsync(fileNode, reason, now, null, innerCt), ct).ConfigureAwait(false);
            log.LogInformation("Trashed reference {NodeId} to blob {BlobId} ({Reason}); the object was not touched", fileNode.Id, blob.Id, reason);
            return new TrashEntry(fileNode, blob, partition);
        }

        var liveSurvivors = (await nodes.ListLiveByBlobAsync(blob.Id, ct).ConfigureAwait(false))
            .Where(n => !string.Equals(n.Id, fileNode.Id, StringComparison.Ordinal))
            .ToList();

        var from = VirtualPath.Parse(fileNode.Path).ToProviderPath();

        if (liveSurvivors.Count > 0)
        {
            // DS §8.3 (a): the object stays live, under whichever reference takes over.
            var newCanonical = BlobService.SelectHolder(liveSurvivors)!;

            var promoteTo = VirtualPath.Parse(newCanonical.Path);

            await blobService.MoveHolderAsync(
                blob,
                partition,
                from,
                promoteTo.ToProviderPath(),
                promoteTo,
                newCanonical.Id,
                afterMove: null,
                async innerCt =>
                {
                    fileNode.IsCanonical = false;
                    await MarkTrashedAsync(fileNode, reason, now, null, innerCt).ConfigureAwait(false);
                    await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);

                    newCanonical.IsCanonical = true;
                    newCanonical.UpdatedAt = now;
                    await nodes.UpdateAsync(newCanonical, innerCt).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            log.LogInformation(
                "Trashed the canonical node {NodeId} for blob {BlobId} ({Reason}); the object moved to {NewCanonical}",
                fileNode.Id,
                blob.Id,
                reason,
                newCanonical.Path);

            return new TrashEntry(fileNode, blob, partition);
        }

        // DS §8.3 (b): the last live reference, so the object itself goes into this node's trash slot with a
        // sidecar beside it. A sidecar the provider refuses fails the trash and the move is undone.
        var slot = TrashPaths.Object(fileNode.Id, VirtualPath.Parse(fileNode.Path).Name);
        var sidecar = new TrashSidecar(fileNode.Path, reason, now, blob.Sha256, blob.Size);

        await blobService.MoveHolderAsync(
            blob,
            partition,
            from,
            slot,
            targetLivePath: null,
            fileNode.Id,
            (adapter, innerCt) => BlobService.WriteSidecarAsync(adapter, fileNode.Id, sidecar, innerCt),
            async innerCt =>
            {
                await MarkTrashedAsync(fileNode, reason, now, blob.ProviderRef, innerCt).ConfigureAwait(false);
                await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Trashed {NodeId} ({Reason}); blob {BlobId} moved into its trash slot",
            fileNode.Id,
            reason,
            blob.Id);

        return new TrashEntry(fileNode, blob, partition);
    }

    public async Task<Page<TrashEntry>> ListAsync(TrashListOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        var limit = Math.Clamp(options.Limit, 1, 5000);
        var page = await nodes.ListTrashedAsync(options.Cursor, limit, options.PathPrefix, ct).ConfigureAwait(false);

        return new Page<TrashEntry>(await ToEntriesAsync(page.Items, ct).ConfigureAwait(false), page.NextCursor);
    }

    public async Task<TrashEntry> GetAsync(string trashNodeId, CancellationToken ct) =>
        await ToEntryAsync(await RequireTrashedAsync(trashNodeId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>Restore (FS §7, DS §8.3 (c)/(d)): the node goes back to <c>trash_original_path</c> or to the
    /// caller's <c>toPath</c>, with the parent folders created on the way (index and provider). A live file in
    /// the way is a <see cref="ConflictException"/> unless <c>overwrite</c> is set, in which case that file is
    /// trashed first — an overwrite like any other.
    ///
    /// <para>Whether anything physical moves depends on where the object is: while a LIVE node holds it the
    /// restored node simply becomes a reference (c); otherwise it comes out of the holder's trash slot onto
    /// the restored path and the restored node becomes canonical (d) — and if the holder was a DIFFERENT
    /// trashed node, that node stays trashed, now without an object of its own.</para>
    ///
    /// <para>A destination that differs only by letter case from a live sibling on the blob's partition, when
    /// that partition matches names case-insensitively, is a <see cref="ConflictException"/> before anything
    /// is trashed or moved (ADR-0031).</para>
    ///
    /// <para>(c) or (d) is chosen, and committed, under the blob's <see cref="BlobLocks"/> entry from fresh
    /// reads (DS §8.3), so a purge of this entry, a trash of the live holder or a second restore cannot slip
    /// in between the decision and the commit. An entry that left the trash meanwhile is a
    /// <see cref="NotFoundException"/>.</para></summary>
    public async Task<NodeInfo> RestoreAsync(RestoreRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var node = await RequireTrashedAsync(request.TrashNodeId, ct).ConfigureAwait(false);
        var destination = request.ToPath ?? VirtualPath.Parse(node.TrashOriginalPath ?? node.Path);

        if (destination.IsRoot || destination.IsVolume)
        {
            throw new InvalidPathException(destination.IsRoot ? "Root" : "FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        // FS §3.3: a queued or running job holding a lock at, under or above the destination refuses the
        // restore before anything is read or moved.
        await jobs.EnsureNotLockedAsync(destination, ct).ConfigureAwait(false);

        // BEFORE the destination is touched: a restore that cannot succeed must change nothing. With
        // `overwrite` the next block trashes whatever live file is in the way, and refusing only afterwards
        // would answer 503 AND cost the caller the file that was already there.
        var (blob, partition) = await RequireReachableContentAsync(node, ct).ConfigureAwait(false);

        // ADR-0031, also before the overwrite below: the restored node lands on the blob's partition, either
        // as the object's new home (d) or as a reference that promotion may later move the object onto (c),
        // so the destination must not differ only by letter case from a sibling there. The node being
        // restored is trashed and is no live sibling of anything, so nothing is excluded.
        await _caseGuard.EnsureNoCaseSiblingAsync([partition], destination, excludingNodeId: null, ct).ConfigureAwait(false);

        var existing = await nodes.GetLiveByPathAsync(destination, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind != NodeKind.File)
            {
                throw new ConflictException($"'{destination}' is an existing folder.");
            }

            if (!request.Overwrite)
            {
                throw new ConflictException($"'{destination}' already exists.");
            }

            // BEFORE the blob lock below: the occupant may reference this very blob, and the lock is not
            // re-entrant.
            await TrashFileAsync(existing, TrashReasons.Overwrite, ct).ConfigureAwait(false);
        }

        // Which of (c)/(d) applies is decided under the blob's lock from fresh reads, and the commit happens
        // under it too: trashing the destination may have re-homed this very blob, and a purge of this entry,
        // a trash of the live holder or another restore may have committed since the reads above.
        using (await blobService.LockBlobAsync(blob.Id, ct).ConfigureAwait(false))
        {
            node = await RequireTrashedAsync(request.TrashNodeId, ct).ConfigureAwait(false);
            var lockedBlobId = blob.Id;
            (blob, partition) = await RequireReachableContentAsync(node, ct).ConfigureAwait(false);
            if (!string.Equals(blob.Id, lockedBlobId, StringComparison.Ordinal))
            {
                throw new ConflictException($"The content of '{node.TrashOriginalPath ?? node.Path}' changed while it was being restored; retry.");
            }

            return await RestoreLockedAsync(node, destination, blob, partition, ct).ConfigureAwait(false);
        }
    }

    /// <summary>DS §8.3 (c)/(d) for <see cref="RestoreAsync"/>, holding the blob's lock and the rows it just
    /// re-read.</summary>
    private async Task<NodeInfo> RestoreLockedAsync(Node node, VirtualPath destination, Blob blob, Partition partition, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false);
        var holdsItsOwnObject = holder is not null && string.Equals(holder.Id, node.Id, StringComparison.Ordinal);

        // (c) — a live node already holds the object, so the restored node is just another reference to it.
        if (holder is not null && holder.State == NodeState.Live && !holdsItsOwnObject)
        {
            await uow.RunInTransactionAsync(
                async innerCt =>
                {
                    var parent = await FolderTree.EnsureAsync(nodes, clock, destination.Parent, innerCt).ConfigureAwait(false);
                    await MarkLiveAsync(node, destination, parent?.Id, canonical: false, now, innerCt).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            log.LogInformation("Restored {NodeId} to {Path} as a reference; nothing moved", node.Id, destination);
            return new NodeInfo(node, blob, partition);
        }

        // (d) — nothing live holds the object: it comes back out of a trash slot.
        var vacated = holder ?? node;
        var vacatedHadSidecar = vacated.TrashProviderRef is not null;
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        await adapter.EnsureFolderAsync(destination.Parent.ToProviderPath(), ct).ConfigureAwait(false);

        await blobService.MoveHolderAsync(
            blob,
            partition,
            BlobService.LocationOf(vacated),
            destination.ToProviderPath(),
            destination,
            node.Id,
            afterMove: null,
            async innerCt =>
            {
                var parent = await FolderTree.EnsureAsync(nodes, clock, destination.Parent, innerCt).ConfigureAwait(false);
                await MarkLiveAsync(node, destination, parent?.Id, canonical: true, now, innerCt).ConfigureAwait(false);
                await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);

                if (!holdsItsOwnObject && holder is not null)
                {
                    // alt-(d): the old holder stays trashed, now without an object of its own.
                    holder.IsCanonical = false;
                    holder.TrashProviderRef = null;
                    await nodes.UpdateAsync(holder, innerCt).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        if (vacatedHadSidecar)
        {
            await DeleteSidecarBestEffortAsync(adapter, vacated.Id).ConfigureAwait(false);
        }

        log.LogInformation("Restored {NodeId} to {Path}; the object came out of {VacatedId}'s trash slot", node.Id, destination, vacated.Id);
        return new NodeInfo(node, blob, partition);
    }

    /// <summary>Purge one entry for good (DS §8.4, FS §7): <c>ref_count--</c>; a holder with references left
    /// hands the object on to the next holder's trash slot (§8.3 (e)); the last reference deletes the object
    /// and its sidecar, drops the blob row and gives the partition its <c>used_bytes</c> back.</summary>
    public async Task PurgeAsync(string trashNodeId, CancellationToken ct) =>
        await PurgeNodeAsync(await RequireTrashedAsync(trashNodeId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>Bulk purge of everything trashed before <c>now - olderThan</c>, in pages. Each entry is
    /// purged on its own, so one provider that refuses a delete does not stop the rest — and so that an
    /// entry whose promote target is under a job lock is SKIPPED rather than turned into a failed sweep
    /// (FS §7): it stays in the trash, and the next sweep, once the job has finished, purges it. The return
    /// value says how many went and how many were left.</summary>
    public async Task<TrashPurgeSummary> PurgeOlderThanAsync(TimeSpan olderThan, CancellationToken ct)
    {
        var cutoff = clock.UtcNow - olderThan;
        var purged = 0;

        // By id, not a counter: a page that made progress is re-read, and a skipped entry is still in it, so
        // a plain counter would report the same entry once per pass.
        var skipped = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var batch = await nodes.ListTrashedOlderThanAsync(cutoff, PurgeBatchSize, ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                break;
            }

            var before = purged;
            foreach (var node in batch)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    await PurgeNodeAsync(node, ct).ConfigureAwait(false);
                    purged++;
                }
                catch (JobConflictException ex)
                {
                    // Not a failure: this entry's object would have to be promoted onto a LIVE path a job
                    // holds. Information, not Warning — a sweep meeting a running folder job is ordinary.
                    if (skipped.Add(node.Id))
                    {
                        log.LogInformation("Skipped trash entry {NodeId} for now: {Reason}", node.Id, ex.Message);
                    }
                }
                catch (Exception ex) when (ex is StorageException or NotFoundException)
                {
                    log.LogWarning(ex, "Failed to purge trash entry {NodeId}; it stays in the trash", node.Id);
                }
            }

            // One page done: a `trash-purge` runs on one scope like any other job, so the entities this page
            // touched are forgotten before the next page is read (DS §8.2). Outside every transaction, and
            // nothing tracked is needed across a page — the next page is a fresh query.
            uow.ResetTracking();

            // Every entry in this page refused: re-reading it would hand back the same rows for ever.
            if (purged == before)
            {
                break;
            }
        }

        log.LogInformation(
            "Purged {Count} trash entries older than {OlderThan}; {SkippedCount} skipped",
            purged,
            olderThan,
            skipped.Count);
        return new TrashPurgeSummary(purged, skipped.Count);
    }

    /// <summary>What the scheduled <c>trash-purge</c> job runs: <see cref="PurgeOlderThanAsync"/> with the
    /// configured <c>trash.retention</c> (FS §7, default 30 days).</summary>
    public Task<TrashPurgeSummary> PurgeExpiredAsync(CancellationToken ct) =>
        PurgeOlderThanAsync(settings.Trash.Retention, ct);

    private async Task PurgeNodeAsync(Node node, CancellationToken ct)
    {
        var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);

        if (blob is null)
        {
            await uow.RunInTransactionAsync(innerCt => nodes.DeleteAsync(node.Id, innerCt), ct).ConfigureAwait(false);
            return;
        }

        await blobService.RemoveReferenceAsync(blob, node, ct).ConfigureAwait(false);
    }

    /// <summary>The blob and partition a restore would read the object from. Both gone means the content
    /// this entry stands for is unreachable — in practice the partition was force-removed out from under it
    /// (FS §4.2, ADR-0019). The row is still a real trash entry (it lists, and it purges index-only), but
    /// there is nothing to restore FROM, and a live node pointing at no content would be a worse answer than
    /// a 503. Called before the destination is touched, so a refused restore changes nothing.
    ///
    /// <para>The partition's STATE is checked here for the same reason (FS §4.2, §7). A restore moves an
    /// object that already exists, on the partition it is already on, and adds not one byte — so
    /// <c>readonly</c> is no obstacle, the same reading that lets a reference copy dedup onto an
    /// <c>active|readonly</c> partition (FS §8.1). Every other state is: <c>disabled</c> does no I/O at all,
    /// <c>unreachable</c> cannot be asked, and <c>draining</c> is being emptied, so putting a file back on it
    /// is the opposite of what the operator asked for. All three answer 503 <c>PartitionUnavailable</c>.</para></summary>
    private async Task<(Blob Blob, Partition Partition)> RequireReachableContentAsync(Node node, CancellationToken ct)
    {
        var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null ? null : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        if (blob is null || partition is null)
        {
            throw new PartitionUnavailableException(
                partition?.Name ?? "(removed)",
                $"The content of '{node.TrashOriginalPath ?? node.Path}' is on a partition that is no longer registered; the entry can be purged but not restored.");
        }

        return partition.State is PartitionState.Active or PartitionState.ReadOnly
            ? (blob, partition)
            : throw new PartitionUnavailableException(
                partition.Name,
                $"Partition '{partition.Name}' is {partition.State}, so the content of '{node.TrashOriginalPath ?? node.Path}' cannot be restored right now.");
    }

    private async Task<Node> RequireTrashedAsync(string trashNodeId, CancellationToken ct) =>
        await nodes.GetTrashedByIdAsync(trashNodeId, ct).ConfigureAwait(false)
        ?? throw new NotFoundException($"Trash entry '{trashNodeId}' does not exist.");

    private async Task MarkTrashedAsync(Node node, string reason, DateTimeOffset now, string? trashProviderRef, CancellationToken ct)
    {
        node.State = NodeState.Trashed;
        node.TrashedAt = now;
        node.TrashOriginalPath = node.Path;
        node.TrashReason = reason;
        node.TrashProviderRef = trashProviderRef;

        // nodes.parent_id is a non-deferrable RESTRICT FK and a folder delete removes its folder rows right
        // after trashing the files under them, so a trashed node cannot keep pointing at one.
        node.ParentId = null;
        node.UpdatedAt = now;
        await nodes.UpdateAsync(node, ct).ConfigureAwait(false);
    }

    private async Task MarkLiveAsync(Node node, VirtualPath path, string? parentId, bool canonical, DateTimeOffset now, CancellationToken ct)
    {
        node.State = NodeState.Live;
        node.ParentId = parentId;
        node.Name = path.Name;
        node.Path = path.Value;
        node.IsCanonical = canonical;
        node.TrashedAt = null;
        node.TrashOriginalPath = null;
        node.TrashReason = null;
        node.TrashProviderRef = null;
        node.UpdatedAt = now;
        await nodes.UpdateAsync(node, ct).ConfigureAwait(false);
    }

    private async Task DeleteSidecarBestEffortAsync(IStorageAdapter adapter, string nodeId)
    {
        try
        {
            await BlobService.DeleteSidecarAsync(adapter, nodeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to delete the trash sidecar of node {NodeId}", nodeId);
        }
    }

    private async Task<TrashEntry> ToEntryAsync(Node node, CancellationToken ct)
    {
        var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null ? null : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        return new TrashEntry(node, blob, partition);
    }

    private async Task<IReadOnlyList<TrashEntry>> ToEntriesAsync(IReadOnlyList<Node> pageNodes, CancellationToken ct)
    {
        var blobIds = pageNodes
            .Where(n => n.BlobId is not null)
            .Select(n => n.BlobId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var blobById = blobIds.Count == 0
            ? new Dictionary<string, Blob>(StringComparer.Ordinal)
            : (await blobs.GetByIdsAsync(blobIds, ct).ConfigureAwait(false)).ToDictionary(b => b.Id, StringComparer.Ordinal);

        var partitionById = (await partitions.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.Id, StringComparer.Ordinal);

        var items = new List<TrashEntry>(pageNodes.Count);
        foreach (var node in pageNodes)
        {
            if (node.BlobId is null || !blobById.TryGetValue(node.BlobId, out var blob))
            {
                items.Add(new TrashEntry(node, null, null));
                continue;
            }

            partitionById.TryGetValue(blob.PartitionId, out var partition);
            items.Add(new TrashEntry(node, blob, partition));
        }

        return items;
    }
}
