using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Namespace-wide operations over the index, coordinated with the provider adapter for the file(s)
/// involved (DS §8.2). Folder move/delete's recursive helpers live in <c>NamespaceService.Folders.cs</c>.</summary>
public sealed partial class NamespaceService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    ILogger<NamespaceService> log)
{
    public async Task<NodeInfo> StatAsync(VirtualPath path, CancellationToken ct)
    {
        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        return await ToNodeInfoAsync(node, ct).ConfigureAwait(false);
    }

    public async Task<Page<NodeInfo>> ListAsync(VirtualPath path, ListOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        string? parentId = null;
        if (!path.IsRoot)
        {
            var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"'{path}' does not exist.");

            if (node.Kind != NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is not a folder.");
            }

            parentId = node.Id;
        }

        var limit = Math.Clamp(options.Limit, 1, 5000);
        var page = options.Recursive
            ? await nodes.ListSubtreeAsync(path, options.Cursor, limit, ct).ConfigureAwait(false)
            : await nodes.ListChildrenAsync(parentId, options.Cursor, limit, ct).ConfigureAwait(false);

        return new Page<NodeInfo>(await ToNodeInfosAsync(page.Items, ct).ConfigureAwait(false), page.NextCursor);
    }

    /// <summary>mkdir -p in the index, in one transaction; idempotent; a live file blocking the chain is a
    /// conflict.</summary>
    public async Task<Node> EnsureFolderAsync(VirtualPath path, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            throw new InvalidPathException("Root", "Cannot create the root folder.");
        }

        return await uow.RunInTransactionAsync(
            async innerCt =>
            {
                Node? parent = null;
                var current = VirtualPath.Root;

                foreach (var segment in path.Segments)
                {
                    current = current.Append(segment);
                    var existing = await nodes.GetLiveByPathAsync(current, innerCt).ConfigureAwait(false);

                    if (existing is not null)
                    {
                        if (existing.Kind != NodeKind.Folder)
                        {
                            throw new ConflictException($"'{current}' is a file, not a folder.");
                        }

                        parent = existing;
                        continue;
                    }

                    var now = clock.UtcNow;
                    var folder = new Node
                    {
                        Id = Id.New(Id.Node),
                        ParentId = parent?.Id,
                        Name = current.Name,
                        Kind = NodeKind.Folder,
                        Path = current.Value,
                        State = NodeState.Live,
                        Mtime = now,
                        CreatedAt = now,
                        UpdatedAt = now,
                        IsCanonical = false,
                    };

                    await nodes.AddAsync(folder, innerCt).ConfigureAwait(false);
                    parent = folder;
                }

                return parent!;
            },
            ct).ConfigureAwait(false);
    }

    public async Task<NodeInfo> MoveAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct)
    {
        var source = await nodes.GetLiveByPathAsync(from, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{from}' does not exist.");

        if (to.IsRoot)
        {
            throw new InvalidPathException("Root", "Cannot move to the root.");
        }

        if (source.Kind == NodeKind.File && to.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        // Validate everything — including "is this even a different path" and "would this bury the source
        // inside itself" — before touching anything at the destination. Checking these only after already
        // deleting whatever sat at `to` meant moving a file onto itself with overwrite:true destroyed it.
        if (from.Equals(to))
        {
            throw new ConflictException($"'{from}' and '{to}' are the same path.");
        }

        if (source.Kind == NodeKind.Folder && from.IsAncestorOf(to))
        {
            throw new ConflictException($"Cannot move '{from}' into its own subtree.");
        }

        var destination = await nodes.GetLiveByPathAsync(to, ct).ConfigureAwait(false);
        if (destination is not null)
        {
            if (destination.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{to}' is an existing folder.");
            }

            if (!overwrite)
            {
                throw new AlreadyExistsException($"'{to}' already exists.");
            }
        }

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        // The destination (if any) is purged from the index as part of each move's own transaction, and its
        // provider object is only ever touched after that commits — see MoveFileAsync/MoveFolderAsync.
        return source.Kind == NodeKind.File
            ? await MoveFileAsync(source, to, destination, ct).ConfigureAwait(false)
            : await MoveFolderAsync(source, from, to, destination, ct).ConfigureAwait(false);
    }

    public async Task<NodeInfo> CopyAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct)
    {
        var source = await nodes.GetLiveByPathAsync(from, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{from}' does not exist.");

        // M1: folder copy is out of scope; NamespaceService.CopyAsync only ever streams a single blob.
        if (source.Kind != NodeKind.File)
        {
            throw new ValidationException("folder copy arrives in M6");
        }

        if (to.IsRoot || to.IsVolume)
        {
            throw new InvalidPathException(to.IsRoot ? "Root" : "FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        if (from.Equals(to))
        {
            throw new ConflictException($"'{from}' and '{to}' are the same path.");
        }

        var destination = await nodes.GetLiveByPathAsync(to, ct).ConfigureAwait(false);
        Blob? destinationBlob = null;
        Partition? destinationPartition = null;
        if (destination is not null)
        {
            if (destination.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{to}' is an existing folder.");
            }

            if (!overwrite)
            {
                throw new AlreadyExistsException($"'{to}' already exists.");
            }

            if (destination.BlobId is not null)
            {
                destinationBlob = await blobs.GetByIdAsync(destination.BlobId, ct).ConfigureAwait(false);
                if (destinationBlob is not null)
                {
                    destinationPartition = await partitions.GetByIdAsync(destinationBlob.PartitionId, ct).ConfigureAwait(false);
                }
            }
        }

        if (source.BlobId is null)
        {
            throw new BlobNotFoundException($"'{from}' has no content.");
        }

        var sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
        var sourcePartition = await partitions.GetByIdAsync(sourceBlob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{sourceBlob.PartitionId}' not found.");

        if (sourcePartition.State == PartitionState.ReadOnly)
        {
            throw new PartitionReadOnlyException($"Partition '{sourcePartition.Name}' is read-only.");
        }

        if (sourcePartition.State != PartitionState.Active)
        {
            throw new PartitionUnavailableException(sourcePartition.Name, $"Partition '{sourcePartition.Name}' is {sourcePartition.State}.");
        }

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        var adapter = await adapters.GetAsync(sourcePartition, ct).ConfigureAwait(false);
        var toProviderPath = to.ToProviderPath();
        var tempPath = to.Parent.ToProviderPath().Combine($".psps-upload-{Ulid.NewString()}-{to.Name}");

        // Write the copy to a temp object FIRST — before touching the destination at all — so a failed copy
        // never disturbs whatever currently occupies `to`.
        ProviderRef tempRef;
        PutResult? streamedTempResult = null;
        try
        {
            if (adapter.Capabilities.HasFlag(AdapterCapabilities.ServerSideCopy))
            {
                tempRef = await adapter.CopyAsync(new ProviderRef(sourceBlob.ProviderRef), tempPath, ct).ConfigureAwait(false);
            }
            else
            {
                var readStream = await adapter.OpenReadAsync(new ProviderRef(sourceBlob.ProviderRef), null, ct).ConfigureAwait(false);
                await using (readStream.ConfigureAwait(false))
                {
                    var options = new PutOptions(source.ContentType, source.Mtime);
                    streamedTempResult = await adapter.PutAsync(tempPath, readStream, sourceBlob.Size, options, ct).ConfigureAwait(false);
                }

                tempRef = streamedTempResult.Ref;
            }
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        // Same as MoveFileAsync: nothing at the destination is touched until the replacement is in place.
        // A same-partition overwrite needs no destination delete at all — the MoveAsync below replaces the
        // object atomically — and a cross-partition one is deleted only after the index transaction commits.
        var samePartitionOverwrite = destinationPartition is not null &&
            string.Equals(sourcePartition.Id, destinationPartition.Id, StringComparison.Ordinal);

        ProviderRef finalRef;
        try
        {
            finalRef = await adapter.MoveAsync(tempRef, toProviderPath, ct).ConfigureAwait(false);
        }
        catch
        {
            // Nothing at `to` was disturbed: its object is still there and its index rows were never
            // purged, so the destination is exactly as it was before the copy started.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        var putResult = streamedTempResult is null
            ? new PutResult(finalRef, sourceBlob.Size, sourceBlob.Md5, sourceBlob.Sha256, sourceBlob.ProviderHash, sourceBlob.ETag, sourceBlob.ProviderHashKind)
            : streamedTempResult with { Ref = finalRef };

        var now = clock.UtcNow;
        var newNodeId = Id.New(Id.Node);
        var newBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = sourceBlob.Sha256,
            Md5 = sourceBlob.Md5,
            Size = sourceBlob.Size,
            ETag = putResult.ETag ?? sourceBlob.ETag,
            // Verbatim from the adapter (ADR-0016): a server-side copy reports the source blob's own kind
            // back (see the PutResult built just above), a streamed copy whatever it actually computed.
            ProviderHashKind = putResult.ProviderHashKind,
            ProviderHash = putResult.ProviderHash ?? sourceBlob.ProviderHash,
            PartitionId = sourcePartition.Id,
            ProviderRef = putResult.Ref.Json,
            HolderNodeId = newNodeId,
            RefCount = 1,
            CreatedAt = now,
        };

        var parentNode = to.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(to.Parent, ct).ConfigureAwait(false);

        Node? newNode = null;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // The destination's index rows go in the SAME transaction that creates the copy's rows, so
                // `to` is never left without a live node: either both happen or neither does.
                if (destination is not null)
                {
                    await PurgeDestinationIndexAsync(destination, innerCt).ConfigureAwait(false);
                }

                // FK-safe order: the node must exist (with BlobId = null) before the blob can name it as
                // holder; only then can the node's BlobId be pointed at the new blob.
                newNode = new Node
                {
                    Id = newNodeId,
                    ParentId = parentNode?.Id,
                    Name = to.Name,
                    Kind = NodeKind.File,
                    Path = to.Value,
                    State = NodeState.Live,
                    Size = sourceBlob.Size,
                    ContentType = source.ContentType,
                    Mtime = source.Mtime,
                    CreatedAt = now,
                    UpdatedAt = now,
                    BlobId = null,
                    IsCanonical = true,
                };
                await nodes.AddAsync(newNode, innerCt).ConfigureAwait(false);

                await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);

                newNode.BlobId = newBlob.Id;
                await nodes.UpdateAsync(newNode, innerCt).ConfigureAwait(false);

                await partitions.AdjustUsedBytesAsync(sourcePartition.Id, sourceBlob.Size, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Cross-partition overwrite only: the destination's object lives on a partition this copy never
        // touched, so nothing else would ever clean it up. Same-partition overwrites never get here — the
        // MoveAsync above already replaced the object atomically. Best effort by design: the copy is
        // committed, and a stray object is a job for a later milestone's scrub, not a reason to fail.
        if (!samePartitionOverwrite && destinationBlob is not null && destinationPartition is not null)
        {
            try
            {
                var destinationAdapter = await adapters.GetAsync(destinationPartition, ct).ConfigureAwait(false);
                await destinationAdapter.DeleteAsync(new ProviderRef(destinationBlob.ProviderRef), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to delete the destination object on partition {Partition} after copying {From} to {To}", destinationPartition.Name, from, to);
            }
        }

        return new NodeInfo(newNode!, newBlob, sourcePartition);
    }

    /// <summary>M1 runs this synchronously and without checkpointing. The index path is rewritten first, then
    /// the provider object is moved, then <c>provider_ref</c> is updated — three steps that no single
    /// transaction can span (a transaction must never wrap an adapter call), so a crash between them leaves
    /// the index and the provider briefly disagreeing: an adapter failure is compensated below, but a
    /// process death is not. M6 converts this whole synchronous path into a checkpointed, resumable,
    /// lock-guarded job (DS §8.2) that can compensate correctly.</summary>
    private async Task<NodeInfo> MoveFileAsync(Node source, VirtualPath to, Node? destination, CancellationToken ct)
    {
        var oldParentId = source.ParentId;
        var oldName = source.Name;
        var oldPath = source.Path;

        // Resolved up front, before the transaction: needed both to decide whether the destination sits on
        // the same partition as the source (in which case the adapter's move below overwrites the
        // destination's object atomically and no explicit delete is needed) and for the move call itself.
        Blob? sourceBlob = null;
        Partition? sourcePartition = null;
        if (source.BlobId is not null)
        {
            sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
                ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
            sourcePartition = await partitions.GetByIdAsync(sourceBlob.PartitionId, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Partition '{sourceBlob.PartitionId}' not found.");
        }

        Blob? destinationBlob = null;
        Partition? destinationPartition = null;
        if (destination?.BlobId is not null)
        {
            destinationBlob = await blobs.GetByIdAsync(destination.BlobId, ct).ConfigureAwait(false);
            if (destinationBlob is not null)
            {
                destinationPartition = await partitions.GetByIdAsync(destinationBlob.PartitionId, ct).ConfigureAwait(false);
            }
        }

        var samePartitionOverwrite = sourcePartition is not null && destinationPartition is not null &&
            string.Equals(sourcePartition.Id, destinationPartition.Id, StringComparison.Ordinal);

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                if (destination is not null)
                {
                    await PurgeDestinationIndexAsync(destination, innerCt).ConfigureAwait(false);
                }

                var parent = to.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(to.Parent, innerCt).ConfigureAwait(false);
                source.ParentId = parent?.Id;
                source.Name = to.Name;
                source.Path = to.Value;
                source.UpdatedAt = clock.UtcNow;
                await nodes.UpdateAsync(source, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (sourceBlob is null || sourcePartition is null)
        {
            return await ToNodeInfoAsync(source, ct).ConfigureAwait(false);
        }

        try
        {
            var adapter = await adapters.GetAsync(sourcePartition, ct).ConfigureAwait(false);
            var newRef = await adapter.MoveAsync(new ProviderRef(sourceBlob.ProviderRef), to.ToProviderPath(), ct).ConfigureAwait(false);
            sourceBlob.ProviderRef = newRef.Json;
            await blobs.UpdateAsync(sourceBlob, ct).ConfigureAwait(false);
        }
        catch
        {
            // Compensate fully: the object never moved on the provider, so restore the index to match
            // reality — both the source's path AND, if a destination was purged above, the destination's own
            // node/blob rows and used-bytes, since its object is still physically there too (same-partition:
            // untouched, because the move that would have overwritten it never happened; cross-partition:
            // was never touched in the first place).
            //
            // The compensation is itself guarded: if it fails, the index is genuinely inconsistent and that
            // must be logged, but the caller still needs the ORIGINAL adapter failure (the reason the move
            // did not happen), not a secondary bookkeeping error that would hide it.
            try
            {
                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        source.ParentId = oldParentId;
                        source.Name = oldName;
                        source.Path = oldPath;
                        source.UpdatedAt = clock.UtcNow;
                        await nodes.UpdateAsync(source, innerCt).ConfigureAwait(false);

                        if (destination is not null && destinationBlob is not null && destinationPartition is not null)
                        {
                            // FK-safe re-creation, the reverse of PurgeDestinationIndexAsync: node (BlobId = null)
                            // → blob → node.BlobId, then the used-bytes this partition lost back.
                            destination.BlobId = null;
                            await nodes.AddAsync(destination, innerCt).ConfigureAwait(false);
                            await blobs.AddAsync(destinationBlob, innerCt).ConfigureAwait(false);
                            destination.BlobId = destinationBlob.Id;
                            await nodes.UpdateAsync(destination, innerCt).ConfigureAwait(false);
                            await partitions.AdjustUsedBytesAsync(destinationPartition.Id, destinationBlob.Size, innerCt).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception compensationEx)
            {
                log.LogError(
                    compensationEx,
                    "Failed to compensate the index after the provider move of {From} to {To} failed; the source's path and any overwritten destination's rows may be inconsistent with the provider and need manual reconciliation",
                    oldPath,
                    to);
            }

            // Rethrows the original adapter failure, stack trace intact — never the compensation's.
            throw;
        }

        // Cross-partition overwrite: the destination's object still exists on its own partition (the move
        // above only ever touched the source's partition) — clean it up now that the index has committed and
        // the new content is safely in place. Same-partition overwrites never get here: the move above
        // already replaced the object atomically (IStorageAdapter.MoveAsync doc comment).
        if (!samePartitionOverwrite && destinationBlob is not null && destinationPartition is not null)
        {
            try
            {
                var destinationAdapter = await adapters.GetAsync(destinationPartition, ct).ConfigureAwait(false);
                await destinationAdapter.DeleteAsync(new ProviderRef(destinationBlob.ProviderRef), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to delete the destination object on partition {Partition} after moving {From} to {To}", destinationPartition.Name, oldPath, to);
            }
        }

        return new NodeInfo(source, sourceBlob, sourcePartition);
    }

    /// <summary>Removes a destination node's INDEX rows only (blob row, then node row, then the used-bytes
    /// adjustment) — never touches the provider. The caller decides separately whether/when the underlying
    /// provider object needs an explicit delete: a same-partition move's own <c>MoveAsync</c> call already
    /// overwrites it atomically; a cross-partition move/copy must delete it itself, after its own work
    /// commits.</summary>
    private async Task<(Blob? Blob, Partition? Partition)> PurgeDestinationIndexAsync(Node destinationNode, CancellationToken innerCt)
    {
        Blob? blob = null;
        Partition? partition = null;

        if (destinationNode.BlobId is not null)
        {
            blob = await blobs.GetByIdAsync(destinationNode.BlobId, innerCt).ConfigureAwait(false);
            if (blob is not null)
            {
                partition = await partitions.GetByIdAsync(blob.PartitionId, innerCt).ConfigureAwait(false);

                // FK-safe order: null the node's reference before deleting the blob row.
                destinationNode.BlobId = null;
                await nodes.UpdateAsync(destinationNode, innerCt).ConfigureAwait(false);
                await blobs.DeleteAsync(blob.Id, innerCt).ConfigureAwait(false);
            }
        }

        await nodes.DeleteAsync(destinationNode.Id, innerCt).ConfigureAwait(false);

        if (blob is not null && partition is not null)
        {
            await partitions.AdjustUsedBytesAsync(partition.Id, -blob.Size, innerCt).ConfigureAwait(false);
        }

        return (blob, partition);
    }

    /// <summary>Permanently removes a single file: provider object, blob row, node row, partition bookkeeping,
    /// then a best-effort provider folder cleanup. M1 interim (no trash until M6): this is unconditional,
    /// used both by <see cref="DeleteAsync"/> and by move/copy overwrite.</summary>
    private async Task DeleteFileAsync(Node fileNode, CancellationToken ct)
    {
        Blob? blob = null;
        Partition? partition = null;

        if (fileNode.BlobId is not null)
        {
            blob = await blobs.GetByIdAsync(fileNode.BlobId, ct).ConfigureAwait(false);
            if (blob is not null)
            {
                partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
                if (partition is not null)
                {
                    var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
                    await adapter.DeleteAsync(new ProviderRef(blob.ProviderRef), ct).ConfigureAwait(false);
                }
            }
        }

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // FK-safe order (blobs.holder_node_id -> nodes.id is a non-deferrable RESTRICT FK): break the
                // node's reference to the blob before deleting the blob row, and delete the blob row before
                // deleting the node row it used to hold.
                if (blob is not null)
                {
                    fileNode.BlobId = null;
                    await nodes.UpdateAsync(fileNode, innerCt).ConfigureAwait(false);
                    await blobs.DeleteAsync(blob.Id, innerCt).ConfigureAwait(false);
                }

                await nodes.DeleteAsync(fileNode.Id, innerCt).ConfigureAwait(false);

                if (partition is not null)
                {
                    await partitions.AdjustUsedBytesAsync(partition.Id, -blob!.Size, innerCt).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        if (partition is not null)
        {
            var parentPath = VirtualPath.Parse(fileNode.Path).Parent;
            await DeleteFolderIfEmptyBestEffortAsync(parentPath, partition, ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteFolderIfEmptyBestEffortAsync(VirtualPath folderPath, Partition partition, CancellationToken ct)
    {
        try
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            await adapter.DeleteFolderIfEmptyAsync(folderPath.ToProviderPath(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to remove now-empty provider folder {Path} on partition {Partition}", folderPath, partition.Name);
        }
    }

    private async Task<NodeInfo> ToNodeInfoAsync(Node node, CancellationToken ct)
    {
        if (node.Kind != NodeKind.File || node.BlobId is null)
        {
            return new NodeInfo(node, null, null);
        }

        var blob = await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null ? null : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        return new NodeInfo(node, blob, partition);
    }

    /// <summary>Batched version of <see cref="ToNodeInfoAsync"/> for listings: one <c>GetByIdsAsync</c> call
    /// for every file's blob and one <c>GetAllAsync</c> call for partitions, instead of two round trips per
    /// file.</summary>
    private async Task<IReadOnlyList<NodeInfo>> ToNodeInfosAsync(IReadOnlyList<Node> pageNodes, CancellationToken ct)
    {
        var blobIds = pageNodes
            .Where(n => n.Kind == NodeKind.File && n.BlobId is not null)
            .Select(n => n.BlobId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var blobById = blobIds.Count == 0
            ? new Dictionary<string, Blob>(StringComparer.Ordinal)
            : (await blobs.GetByIdsAsync(blobIds, ct).ConfigureAwait(false)).ToDictionary(b => b.Id, StringComparer.Ordinal);

        var allPartitions = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        var partitionById = allPartitions.ToDictionary(p => p.Id, StringComparer.Ordinal);

        var items = new List<NodeInfo>(pageNodes.Count);
        foreach (var node in pageNodes)
        {
            if (node.Kind != NodeKind.File || node.BlobId is null || !blobById.TryGetValue(node.BlobId, out var blob))
            {
                items.Add(new NodeInfo(node, null, null));
                continue;
            }

            partitionById.TryGetValue(blob.PartitionId, out var partition);
            items.Add(new NodeInfo(node, blob, partition));
        }

        return items;
    }
}
