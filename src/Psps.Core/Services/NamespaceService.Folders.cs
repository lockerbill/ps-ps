using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Folder move, copy and delete: the operations that touch more than one node, and therefore — since
/// M6 — the operations that become JOBS (FS §3.3, DS §8.2).
///
/// <para>The rule is the same for all three: a subtree holding at least one file is turned into a queued job
/// with the relevant prefixes locked, and the caller gets a <see cref="Job"/> back (REST answers <c>202</c>);
/// a subtree holding no files at all is pure index work with nothing to checkpoint, so it still happens
/// synchronously and the caller gets a node. What the jobs then DO lives in
/// <c>Psps.Core/Jobs/Handlers/Folder*Job.cs</c>; this file owns the decision, the enqueue and the index
/// helpers the handlers share with the synchronous paths.</para></summary>
public sealed partial class NamespaceService
{
    /// <summary>How many folder rows one <c>ListSubtreeAsync</c> page collects while walking a subtree.</summary>
    private const int SubtreePageSize = 5000;

    /// <summary>FS §7 delete. Each file underneath goes to the TRASH unless <paramref name="permanent"/> is
    /// set (admin only, authorised at the REST layer), and the folder rows themselves go last — they are not
    /// content, so there is nothing to trash about them.
    ///
    /// <para>A file, and a folder whose subtree holds no files, are deleted here and now. Anything with files
    /// under it becomes a <c>folder-delete</c> job locking <paramref name="path"/> (DS §8.2): an unbounded
    /// number of provider round trips is exactly what a job exists for, and the lock is what stops a client
    /// writing into a subtree that is half deleted.</para></summary>
    public async Task<DeleteOutcome> DeleteAsync(VirtualPath path, bool recursive, bool permanent, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            throw new InvalidPathException("Root", "Cannot delete the root.");
        }

        await EnsureWritableAsync(path, ct).ConfigureAwait(false);

        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        if (node.Kind == NodeKind.File)
        {
            await DeleteFileAsync(node, permanent, ct).ConfigureAwait(false);
            return new DeleteOutcome(null);
        }

        var hasChildren = await nodes.HasLiveChildrenAsync(node.Id, ct).ConfigureAwait(false);
        if (hasChildren && !recursive)
        {
            throw new ConflictException($"'{path}' is not empty.");
        }

        var fileCount = await nodes.CountLiveFilesUnderAsync(path, ct).ConfigureAwait(false);
        if (fileCount == 0)
        {
            // Nothing to trash and nothing to ask a provider: the whole operation is the folder rows, which
            // is one transaction. No object was ever attributed to a partition here, so no provider folder
            // can be attributed to one either.
            await DeleteFolderRowsAsync(path, ct).ConfigureAwait(false);
            return new DeleteOutcome(null);
        }

        var partitionIds = await nodes.ListPartitionIdsUnderAsync(path, ct).ConfigureAwait(false);
        var bytesTotal = await nodes.SumLiveFileBytesUnderAsync(path, ct).ConfigureAwait(false);
        var job = await jobs.EnqueueAsync(
            new EnqueueJob(
                JobKinds.FolderDelete,
                new FolderDeleteParams(path.Value, permanent, bytesTotal),
                partitionIds,
                [path]),
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Folder delete enqueued as job {JobId} over {FileCount} file(s) on {PartitionCount} partition(s)",
            job.Id,
            fileCount,
            partitionIds.Count);

        return new DeleteOutcome(job);
    }

    /// <summary>Removes a volume that holds no objects, together with the folder rows underneath it — the
    /// operation behind S3's <c>DeleteBucket</c> (FS §14.1), where "empty" is measured in objects rather
    /// than in nodes: the folder rows a client's uploads created along the way are not objects it can see or
    /// delete, so making it responsible for them would leave every emptied bucket undeletable.
    ///
    /// <para><b>This method can never delete a provider object.</b> The emptiness test and the row deletes
    /// are one transaction (<c>BEGIN IMMEDIATE</c>, so the count and the deletes are serialized against any
    /// other writer), and a live file found by the re-check aborts the whole thing with
    /// <see cref="ConflictException"/> — which is what closes the window a check-then-act
    /// <c>DeleteAsync(recursive: true)</c> left open, where a file created between the caller's check and
    /// the delete was destroyed. It makes no provider call at all — see the note at the end of the
    /// method.</para>
    ///
    /// <para>The emptiness test is not enough on its own, which is why the path lock is taken too (DS §8.2).
    /// A <c>folder-copy</c> into this volume has its destination folder rows but not yet a single file, and
    /// a <c>folder-delete</c> that has trashed everything has none left — both count zero live files while
    /// being anything but finished with the volume. The ancestor rule then refuses the <c>rb</c> while a job
    /// holds a prefix anywhere underneath.</para></summary>
    public async Task DeleteVolumeIfNoFilesAsync(VirtualPath volume, CancellationToken ct)
    {
        if (!volume.IsVolume)
        {
            throw new InvalidPathException("NotAVolume", "Only a top-level volume can be deleted this way.");
        }

        await EnsureWritableAsync(volume, ct).ConfigureAwait(false);

        var node = await nodes.GetLiveByPathAsync(volume, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{volume}' does not exist.");

        if (node.Kind != NodeKind.Folder)
        {
            throw new ConflictException($"'{volume}' is not a folder.");
        }

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // Inside the transaction, so it is a fact about the rows this transaction is deleting and
                // not about a state the volume was in a page-walk ago.
                if (await nodes.CountLiveFilesUnderAsync(volume, innerCt).ConfigureAwait(false) > 0)
                {
                    throw new ConflictException($"'{volume}' is not empty.");
                }

                foreach (var folderId in await CollectFolderIdsDeepestFirstAsync(volume, innerCt).ConfigureAwait(false))
                {
                    await nodes.DeleteAsync(folderId, innerCt).ConfigureAwait(false);
                }

                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Nothing on any provider is touched. A volume with no objects under it names no partition:
        // the only thing that ever attributed a provider directory to one was the blob of a file inside it,
        // and there is none left — which is exactly the state this method insists on before it deletes a
        // row. An emptied provider directory is therefore left where it is (a REST-path artefact M8's scrub
        // owns), and no delete of any kind reaches an adapter from here.
    }

    /// <summary>Enqueues the <c>folder-move</c> job (DS §8.2), or does the whole move here when the subtree
    /// holds no files.
    ///
    /// <para>The job row and the subtree's path rewrite are ONE transaction, which is the heart of the
    /// design: the moment the job exists, every read already sees the new tree, and every <c>provider_ref</c>
    /// still points at the old objects, so downloads keep working while the job catches the objects up one at
    /// a time. Both prefixes are locked, so nothing can be written into the vacated old paths or the
    /// not-yet-populated new ones.</para></summary>
    private async Task<MoveOutcome> MoveFolderAsync(Node source, VirtualPath from, VirtualPath to, CancellationToken ct)
    {
        var fileCount = await nodes.CountLiveFilesUnderAsync(from, ct).ConfigureAwait(false);
        if (fileCount == 0)
        {
            await uow.RunInTransactionAsync(
                innerCt => RewriteSubtreeAsync(source, from, to, innerCt),
                ct).ConfigureAwait(false);

            return new MoveOutcome(await ToNodeInfoAsync(source, ct).ConfigureAwait(false), null);
        }

        var partitionIds = await nodes.ListPartitionIdsUnderAsync(from, ct).ConfigureAwait(false);

        // Measured over the OLD paths, before the rewrite below moves them: a move keeps every file it had,
        // so this is the size of the job either way.
        var bytesTotal = await nodes.SumLiveFileBytesUnderAsync(from, ct).ConfigureAwait(false);

        Job? job = null;
        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await RewriteSubtreeAsync(source, from, to, innerCt).ConfigureAwait(false);
                job = await jobs.EnqueueAsync(
                    new EnqueueJob(
                        JobKinds.FolderMove,
                        new FolderMoveParams(from.Value, to.Value, bytesTotal),
                        partitionIds,
                        [from, to]),
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Folder move enqueued as job {JobId} over {FileCount} file(s) on {PartitionCount} partition(s)",
            job!.Id,
            fileCount,
            partitionIds.Count);

        return new MoveOutcome(null, job);
    }

    /// <summary>Enqueues the <c>folder-copy</c> job, or copies the (file-less) subtree here and now. Only the
    /// destination is locked: a copy reads the source and writes the destination, so there is no reason to
    /// stop anyone writing at the source while it runs.</summary>
    private async Task<MoveOutcome> CopyFolderAsync(VirtualPath from, VirtualPath to, CancellationToken ct)
    {
        var fileCount = await nodes.CountLiveFilesUnderAsync(from, ct).ConfigureAwait(false);
        if (fileCount == 0)
        {
            var root = await uow.RunInTransactionAsync(
                innerCt => CopyFolderRowsAsync(from, to, innerCt),
                ct).ConfigureAwait(false);

            return new MoveOutcome(new NodeInfo(root, null, null), null);
        }

        var partitionIds = await nodes.ListPartitionIdsUnderAsync(from, ct).ConfigureAwait(false);
        var bytesTotal = await nodes.SumLiveFileBytesUnderAsync(from, ct).ConfigureAwait(false);
        var job = await jobs.EnqueueAsync(
            new EnqueueJob(
                JobKinds.FolderCopy,
                new FolderCopyParams(from.Value, to.Value, bytesTotal),
                partitionIds,
                [to]),
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Folder copy enqueued as job {JobId} over {FileCount} file(s) on {PartitionCount} partition(s)",
            job.Id,
            fileCount,
            partitionIds.Count);

        return new MoveOutcome(null, job);
    }

    // ---- shared with the job handlers (Psps.Core/Jobs/Handlers) ----

    /// <summary>DS §8.2's index half of a folder move: every live path under <paramref name="from"/> is
    /// rewritten to sit under <paramref name="to"/>, and the subtree root itself is re-parented and renamed.
    /// Caller supplies the transaction — the whole point is that this and the job row commit together.</summary>
    private async Task RewriteSubtreeAsync(Node source, VirtualPath from, VirtualPath to, CancellationToken ct)
    {
        await nodes.RewriteSubtreePathsAsync(from, to, ct).ConfigureAwait(false);

        var parent = to.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(to.Parent, ct).ConfigureAwait(false);
        source.ParentId = parent?.Id;
        source.Name = to.Name;
        source.Path = to.Value;
        source.UpdatedAt = clock.UtcNow;
        await nodes.UpdateAsync(source, ct).ConfigureAwait(false);
    }

    /// <summary>Mirrors the source subtree's FOLDER rows under <paramref name="to"/> (mkdir -p, idempotent),
    /// so a folder copy reproduces empty folders too and every file the job copies already has a parent.
    /// Returns the destination root node.</summary>
    internal async Task<Node> CopyFolderRowsAsync(VirtualPath from, VirtualPath to, CancellationToken ct)
    {
        var root = (await FolderTree.EnsureAsync(nodes, clock, to, ct).ConfigureAwait(false))!;

        string? cursor = null;
        do
        {
            var page = await nodes.ListSubtreeAsync(from, cursor, SubtreePageSize, ct).ConfigureAwait(false);
            foreach (var descendant in page.Items)
            {
                if (descendant.Kind == NodeKind.Folder)
                {
                    await FolderTree.EnsureAsync(nodes, clock, Remap(VirtualPath.Parse(descendant.Path), from, to), ct)
                        .ConfigureAwait(false);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return root;
    }

    /// <summary>Removes <paramref name="path"/>'s folder rows, deepest first, in one transaction, and reports
    /// the paths removed (deepest first, the subtree root last) so the caller can offer each of them to the
    /// providers involved. A subtree root that is already gone — a resumed job that got this far last time —
    /// is not an error and reports nothing.</summary>
    internal async Task<IReadOnlyList<VirtualPath>> DeleteFolderRowsAsync(VirtualPath path, CancellationToken ct)
    {
        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (node is null || node.Kind != NodeKind.Folder)
        {
            return [];
        }

        var folderPaths = await ListSubtreeFolderPathsAsync(path, ct).ConfigureAwait(false);

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                foreach (var folderId in await CollectFolderIdsDeepestFirstAsync(path, innerCt).ConfigureAwait(false))
                {
                    await nodes.DeleteAsync(folderId, innerCt).ConfigureAwait(false);
                }

                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return folderPaths;
    }

    /// <summary>Every folder path in the subtree, deepest first, with <paramref name="root"/> itself last —
    /// the order <c>DeleteFolderIfEmptyAsync</c> has to be offered them in (DS §5.2), since a parent is only
    /// empty once its children are gone.</summary>
    internal async Task<IReadOnlyList<VirtualPath>> ListSubtreeFolderPathsAsync(VirtualPath root, CancellationToken ct)
    {
        var paths = new List<VirtualPath>();
        string? cursor = null;
        do
        {
            var page = await nodes.ListSubtreeAsync(root, cursor, SubtreePageSize, ct).ConfigureAwait(false);
            foreach (var descendant in page.Items)
            {
                if (descendant.Kind == NodeKind.Folder)
                {
                    paths.Add(VirtualPath.Parse(descendant.Path));
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        // ListSubtreeAsync is path-ordered shallow-to-deep, so reversing gives deepest-first; the root goes
        // last of all.
        paths.Reverse();
        paths.Add(root);
        return paths;
    }

    /// <summary>Offers every folder in <paramref name="folderPaths"/> to every partition in
    /// <paramref name="partitionIds"/>, best effort. A partition that never held anything under that folder
    /// simply has nothing to remove, so the over-offer costs a no-op rather than a wrong delete — and
    /// <c>DeleteFolderIfEmptyAsync</c> can never remove a folder that still has an object in it.</summary>
    internal async Task CleanProviderFoldersAsync(
        IReadOnlyCollection<string> partitionIds,
        IReadOnlyList<VirtualPath> folderPaths,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partitionIds);
        ArgumentNullException.ThrowIfNull(folderPaths);

        foreach (var partitionId in partitionIds)
        {
            var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false);
            if (partition is null)
            {
                continue;
            }

            foreach (var folderPath in folderPaths)
            {
                await DeleteFolderIfEmptyBestEffortAsync(folderPath, partition, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Maps a path under <paramref name="oldRoot"/> onto the same relative position under
    /// <paramref name="newRoot"/> — used both ways round: to find where a moved file's object still is, and to
    /// find where a copied file's node should go.</summary>
    internal static VirtualPath Remap(VirtualPath path, VirtualPath oldRoot, VirtualPath newRoot)
    {
        var result = newRoot;
        for (var i = oldRoot.Segments.Length; i < path.Segments.Length; i++)
        {
            result = result.Append(path.Segments[i]);
        }

        return result;
    }

    private async Task<List<string>> CollectFolderIdsDeepestFirstAsync(VirtualPath root, CancellationToken ct)
    {
        var folderIds = new List<string>();
        string? cursor = null;
        do
        {
            var page = await nodes.ListSubtreeAsync(root, cursor, SubtreePageSize, ct).ConfigureAwait(false);
            foreach (var descendant in page.Items)
            {
                if (descendant.Kind == NodeKind.Folder)
                {
                    folderIds.Add(descendant.Id);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        folderIds.Reverse();
        return folderIds;
    }
}
