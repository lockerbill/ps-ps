using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Folder move and (recursive) folder delete: the operations that touch more than one node.</summary>
public sealed partial class NamespaceService
{
    public async Task DeleteAsync(VirtualPath path, bool recursive, CancellationToken ct)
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
            await DeleteFileAsync(node, ct).ConfigureAwait(false);
            return;
        }

        var hasChildren = await nodes.HasLiveChildrenAsync(node.Id, ct).ConfigureAwait(false);
        if (hasChildren && !recursive)
        {
            throw new ConflictException($"'{path}' is not empty.");
        }

        var partitionsInvolved = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var file in nodes.StreamLiveFilesUnderAsync(path, ct).ConfigureAwait(false))
        {
            if (file.BlobId is not null)
            {
                var blob = await blobs.GetByIdAsync(file.BlobId, ct).ConfigureAwait(false);
                if (blob is not null)
                {
                    partitionsInvolved.Add(blob.PartitionId);
                }
            }

            await DeleteFileAsync(file, ct).ConfigureAwait(false);
        }

        // Folder rows deepest-first: ListSubtreeAsync is path-ordered shallow-to-deep, so reversing the
        // collected pages gives deepest-first; the subtree root itself is deleted last of all.
        var folderIds = new List<string>();
        var folderPaths = new List<VirtualPath>();
        string? cursor = null;
        do
        {
            var page = await nodes.ListSubtreeAsync(path, cursor, 5000, ct).ConfigureAwait(false);
            foreach (var descendant in page.Items)
            {
                if (descendant.Kind == NodeKind.Folder)
                {
                    folderIds.Add(descendant.Id);
                    folderPaths.Add(VirtualPath.Parse(descendant.Path));
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        folderIds.Reverse();
        folderPaths.Reverse();
        folderPaths.Add(path);

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                foreach (var folderId in folderIds)
                {
                    await nodes.DeleteAsync(folderId, innerCt).ConfigureAwait(false);
                }

                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        foreach (var partitionId in partitionsInvolved)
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
    /// method.</para></summary>
    public async Task DeleteVolumeIfNoFilesAsync(VirtualPath volume, CancellationToken ct)
    {
        if (!volume.IsVolume)
        {
            throw new InvalidPathException("NotAVolume", "Only a top-level volume can be deleted this way.");
        }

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

                // Folder rows deepest-first, exactly as DeleteAsync orders them: ListSubtreeAsync is
                // path-ordered shallow-to-deep, so the collected pages reversed are deepest-first, and the
                // volume row itself goes last.
                var folderIds = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await nodes.ListSubtreeAsync(volume, cursor, 5000, innerCt).ConfigureAwait(false);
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

                foreach (var folderId in folderIds)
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

    /// <summary>M1 runs this synchronously and without checkpointing; a mid-move failure can leave some
    /// files already moved on their provider while the index has already committed the new paths, and — if
    /// this move overwrote a destination file — with no compensation for that purge either: unlike the
    /// single-file <see cref="MoveFileAsync"/> path, restoring a potentially large already-rewritten subtree
    /// on top of the failure isn't cheap enough to do inline here. M6 converts this whole synchronous path
    /// into a checkpointed, resumable, lock-guarded job (DS §8.2) that can compensate correctly.</summary>
    private async Task<NodeInfo> MoveFolderAsync(Node source, VirtualPath from, VirtualPath to, Node? destination, CancellationToken ct)
    {
        Blob? destinationBlob = null;
        Partition? destinationPartition = null;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // A folder move has no single "source partition" to compare the destination against (it
                // spans however many partitions its files live on), so an overwritten destination file's
                // object is always deleted explicitly below, never relied on to be overwritten atomically.
                if (destination is not null)
                {
                    (destinationBlob, destinationPartition) = await PurgeDestinationIndexAsync(destination, innerCt).ConfigureAwait(false);
                }

                await nodes.RewriteSubtreePathsAsync(from, to, innerCt).ConfigureAwait(false);

                var parent = to.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(to.Parent, innerCt).ConfigureAwait(false);
                source.ParentId = parent?.Id;
                source.Name = to.Name;
                source.Path = to.Value;
                source.UpdatedAt = clock.UtcNow;
                await nodes.UpdateAsync(source, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        var partitionsInvolved = new HashSet<string>(StringComparer.Ordinal);

        // Old provider folder paths emptied by the move, grouped by partition, so each partition's now-empty
        // folders can be cleaned up deepest-first below — every ancestor between the old source root
        // (inclusive) and each moved file's old parent (inclusive), derived from the file's new path since the
        // index rewrite above already replaced `from` with `to` on every row.
        var emptiedFoldersByPartition = new Dictionary<string, HashSet<VirtualPath>>(StringComparer.Ordinal);

        try
        {
            await foreach (var file in nodes.StreamLiveFilesUnderAsync(to, ct).ConfigureAwait(false))
            {
                if (file.BlobId is null)
                {
                    continue;
                }

                var blob = await blobs.GetByIdAsync(file.BlobId, ct).ConfigureAwait(false);
                if (blob is null)
                {
                    continue;
                }

                var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
                if (partition is null)
                {
                    continue;
                }

                partitionsInvolved.Add(partition.Id);

                var filePath = VirtualPath.Parse(file.Path);
                var oldFilePath = RemapUnderOldRoot(filePath, to, from);

                if (!emptiedFoldersByPartition.TryGetValue(partition.Id, out var folderSet))
                {
                    folderSet = new HashSet<VirtualPath>();
                    emptiedFoldersByPartition[partition.Id] = folderSet;
                }

                CollectAncestorFolders(oldFilePath, from, folderSet);

                // A non-canonical node's object is not the one at its path — the canonical node's is, and
                // that node may well be outside this subtree — so a reference moves in the index only
                // (FS §8.1). Its old provider folders are still collected above: the upload that created the
                // reference created them.
                if (!file.IsCanonical)
                {
                    continue;
                }

                var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
                var moved = await adapter.MoveAsync(new ProviderRef(blob.ProviderRef), filePath.ToProviderPath(), ct).ConfigureAwait(false);
                blob.ProviderRef = moved.Ref.Json;
                moved.ApplyTo(blob);
                await blobs.UpdateAsync(blob, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Folder move from {From} to {To} failed partway through", from, to);
            throw;
        }

        foreach (var partitionId in partitionsInvolved)
        {
            var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false);
            if (partition is null || !emptiedFoldersByPartition.TryGetValue(partitionId, out var folders))
            {
                continue;
            }

            // Deepest-first, then ordinal, mirroring DeleteAsync's cleanup order (DS §5.2).
            foreach (var folderPath in folders
                .OrderByDescending(f => f.Segments.Length)
                .ThenBy(f => f.Value, StringComparer.Ordinal))
            {
                await DeleteFolderIfEmptyBestEffortAsync(folderPath, partition, ct).ConfigureAwait(false);
            }
        }

        // Only now that the whole move has committed and completed do we touch a purged destination's own
        // object — deleting it any earlier would risk losing it if the move then failed partway through.
        if (destinationBlob is not null && destinationPartition is not null)
        {
            try
            {
                var destinationAdapter = await adapters.GetAsync(destinationPartition, ct).ConfigureAwait(false);
                await destinationAdapter.DeleteAsync(new ProviderRef(destinationBlob.ProviderRef), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to delete the destination object on partition {Partition} after folder move from {From} to {To}", destinationPartition.Name, from, to);
            }
        }

        return await ToNodeInfoAsync(source, ct).ConfigureAwait(false);
    }

    /// <summary>Maps a path already rewritten under the destination subtree back to what it was under the
    /// source subtree before <see cref="INodeRepository.RewriteSubtreePathsAsync"/> ran — same relative suffix,
    /// old root instead of new root.</summary>
    private static VirtualPath RemapUnderOldRoot(VirtualPath pathUnderNewRoot, VirtualPath newRoot, VirtualPath oldRoot)
    {
        var result = oldRoot;
        for (var i = newRoot.Segments.Length; i < pathUnderNewRoot.Segments.Length; i++)
        {
            result = result.Append(pathUnderNewRoot.Segments[i]);
        }

        return result;
    }

    /// <summary>Adds every folder path from <paramref name="root"/> (inclusive) down to
    /// <paramref name="filePath"/>'s parent (inclusive) to <paramref name="folders"/>.</summary>
    private static void CollectAncestorFolders(VirtualPath filePath, VirtualPath root, HashSet<VirtualPath> folders)
    {
        var ancestor = filePath.Parent;
        while (true)
        {
            folders.Add(ancestor);
            if (ancestor.Equals(root) || ancestor.IsRoot)
            {
                break;
            }

            ancestor = ancestor.Parent;
        }
    }
}
