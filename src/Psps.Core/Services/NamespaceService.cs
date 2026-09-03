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

        // Every check passed: only now is it safe to remove whatever previously sat at the destination.
        if (destination is not null)
        {
            await DeleteFileAsync(destination, ct).ConfigureAwait(false);
        }

        return source.Kind == NodeKind.File
            ? await MoveFileAsync(source, to, ct).ConfigureAwait(false)
            : await MoveFolderAsync(source, from, to, ct).ConfigureAwait(false);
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

        // Every check passed (including the partition being usable): only now is it safe to remove whatever
        // previously sat at the destination.
        if (destination is not null)
        {
            await DeleteFileAsync(destination, ct).ConfigureAwait(false);
        }

        var adapter = await adapters.GetAsync(sourcePartition, ct).ConfigureAwait(false);
        var toProviderPath = to.ToProviderPath();
        var tempPath = to.Parent.ToProviderPath().Combine($".psps-upload-{Ulid.NewString()}-{to.Name}");

        PutResult putResult;
        try
        {
            if (adapter.Capabilities.HasFlag(AdapterCapabilities.ServerSideCopy))
            {
                var tempRef = await adapter.CopyAsync(new ProviderRef(sourceBlob.ProviderRef), tempPath, ct).ConfigureAwait(false);
                var finalRef = await adapter.MoveAsync(tempRef, toProviderPath, ct).ConfigureAwait(false);
                putResult = new PutResult(finalRef, sourceBlob.Size, sourceBlob.Md5, sourceBlob.Sha256, sourceBlob.ProviderHash, sourceBlob.ETag);
            }
            else
            {
                var readStream = await adapter.OpenReadAsync(new ProviderRef(sourceBlob.ProviderRef), null, ct).ConfigureAwait(false);
                PutResult tempResult;
                await using (readStream.ConfigureAwait(false))
                {
                    var options = new PutOptions(source.ContentType, source.Mtime);
                    tempResult = await adapter.PutAsync(tempPath, readStream, sourceBlob.Size, options, ct).ConfigureAwait(false);
                }

                var finalRef = await adapter.MoveAsync(tempResult.Ref, toProviderPath, ct).ConfigureAwait(false);
                putResult = tempResult with { Ref = finalRef };
            }
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        var now = clock.UtcNow;
        var newNodeId = Id.New(Id.Node);
        var newBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = sourceBlob.Sha256,
            Md5 = sourceBlob.Md5,
            Size = sourceBlob.Size,
            ETag = putResult.ETag ?? sourceBlob.ETag,
            ProviderHashKind = putResult.Md5 is not null ? "md5" : sourceBlob.ProviderHashKind,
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

        return new NodeInfo(newNode!, newBlob, sourcePartition);
    }

    private async Task<NodeInfo> MoveFileAsync(Node source, VirtualPath to, CancellationToken ct)
    {
        var oldParentId = source.ParentId;
        var oldName = source.Name;
        var oldPath = source.Path;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                var parent = to.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(to.Parent, innerCt).ConfigureAwait(false);
                source.ParentId = parent?.Id;
                source.Name = to.Name;
                source.Path = to.Value;
                source.UpdatedAt = clock.UtcNow;
                await nodes.UpdateAsync(source, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (source.BlobId is null)
        {
            return await ToNodeInfoAsync(source, ct).ConfigureAwait(false);
        }

        var blob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        try
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            var newRef = await adapter.MoveAsync(new ProviderRef(blob.ProviderRef), to.ToProviderPath(), ct).ConfigureAwait(false);
            blob.ProviderRef = newRef.Json;
            await blobs.UpdateAsync(blob, ct).ConfigureAwait(false);
        }
        catch
        {
            // Compensate: the object never moved on the provider, so restore the index to match reality.
            source.ParentId = oldParentId;
            source.Name = oldName;
            source.Path = oldPath;
            source.UpdatedAt = clock.UtcNow;
            await nodes.UpdateAsync(source, ct).ConfigureAwait(false);
            throw;
        }

        return new NodeInfo(source, blob, partition);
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
