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

        var items = new List<NodeInfo>(page.Items.Count);
        foreach (var node in page.Items)
        {
            items.Add(await ToNodeInfoAsync(node, ct).ConfigureAwait(false));
        }

        return new Page<NodeInfo>(items, page.NextCursor);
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

            await DeleteFileAsync(destination, ct).ConfigureAwait(false);
        }

        if (source.Kind == NodeKind.Folder && (from.Equals(to) || from.IsAncestorOf(to)))
        {
            throw new ConflictException($"Cannot move '{from}' into its own subtree.");
        }

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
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

            await DeleteFileAsync(destination, ct).ConfigureAwait(false);
        }

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        if (source.BlobId is null)
        {
            throw new BlobNotFoundException($"'{from}' has no content.");
        }

        var sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
        var sourcePartition = await partitions.GetByIdAsync(sourceBlob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{sourceBlob.PartitionId}' not found.");

        var adapter = await adapters.GetAsync(sourcePartition, ct).ConfigureAwait(false);
        var toProviderPath = to.ToProviderPath();

        PutResult putResult;
        if (adapter.Capabilities.HasFlag(AdapterCapabilities.ServerSideCopy))
        {
            var newRef = await adapter.CopyAsync(new ProviderRef(sourceBlob.ProviderRef), toProviderPath, ct).ConfigureAwait(false);
            putResult = new PutResult(newRef, sourceBlob.Size, sourceBlob.Md5, sourceBlob.Sha256, sourceBlob.ProviderHash, sourceBlob.ETag);
        }
        else
        {
            var readStream = await adapter.OpenReadAsync(new ProviderRef(sourceBlob.ProviderRef), null, ct).ConfigureAwait(false);
            await using (readStream.ConfigureAwait(false))
            {
                var options = new PutOptions(source.ContentType, source.Mtime);
                putResult = await adapter.PutAsync(toProviderPath, readStream, sourceBlob.Size, options, ct).ConfigureAwait(false);
            }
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
        var newNode = new Node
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
            BlobId = newBlob.Id,
            IsCanonical = true,
        };

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);
                await nodes.AddAsync(newNode, innerCt).ConfigureAwait(false);
                await partitions.AdjustUsedBytesAsync(sourcePartition.Id, sourceBlob.Size, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return new NodeInfo(newNode, newBlob, sourcePartition);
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
                if (blob is not null)
                {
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
}
