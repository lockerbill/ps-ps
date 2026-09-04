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

/// <summary>Namespace-wide operations over the index, coordinated with the provider adapter for the file(s)
/// involved (DS §8.2). Folder move/delete's recursive helpers live in <c>NamespaceService.Folders.cs</c>.
///
/// <para>Every operation here is dedup-aware (FS §8.1): a file may share its blob with other nodes, so a
/// delete or an overwrite is a <see cref="BlobService.RemoveReferenceAsync"/> rather than an unconditional
/// object delete, a copy in <c>dedup.mode: reference</c> creates a reference instead of a second object, and
/// moving a non-canonical node is pure index work because its object is not the one at that path.</para></summary>
public sealed partial class NamespaceService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    BlobService blobService,
    IPspsSettings settings,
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

        if (destination is not null && await TryRemoveSharedDestinationAsync(destination, ct).ConfigureAwait(false))
        {
            destination = null;

            // A promotion may have made the source canonical (it can be the very node the destination's
            // object was moved onto), so the snapshot loaded above is no longer trustworthy.
            source = await nodes.GetLiveByPathAsync(from, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"'{from}' does not exist.");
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

        if (IsDedupOn)
        {
            return await CopyAsReferenceAsync(source, sourceBlob, sourcePartition, to, destination, ct).ConfigureAwait(false);
        }

        if (destination is not null && await TryRemoveSharedDestinationAsync(destination, ct).ConfigureAwait(false))
        {
            destination = null;
            destinationBlob = null;
            destinationPartition = null;

            // A promotion may have moved the shared object onto the SOURCE's path, changing its provider_ref.
            sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
                ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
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

    /// <summary><c>dedup.mode: reference</c> (FS §3.3, §8.1): a copy creates a second node pointing at the
    /// SAME blob, so no bytes are read, written or counted — the provider is not touched at all and the
    /// source's own object stays canonical where it is.</summary>
    private async Task<NodeInfo> CopyAsReferenceAsync(
        Node source,
        Blob sourceBlob,
        Partition sourcePartition,
        VirtualPath to,
        Node? destination,
        CancellationToken ct)
    {
        if (destination is not null)
        {
            if (string.Equals(destination.BlobId, sourceBlob.Id, StringComparison.Ordinal))
            {
                // The destination already references exactly this content. Removing that reference and
                // adding it straight back would, when it is the blob's last one, delete the very object the
                // new reference is about to point at — so leave it alone, the way step 7 of the upload
                // pipeline leaves an identical re-upload alone.
                return new NodeInfo(destination, sourceBlob, sourcePartition);
            }

            var destinationBlob = destination.BlobId is null
                ? null
                : await blobs.GetByIdAsync(destination.BlobId, ct).ConfigureAwait(false);

            if (destinationBlob is not null)
            {
                await blobService.RemoveReferenceAsync(destinationBlob, destination, ct).ConfigureAwait(false);
            }
            else
            {
                await uow.RunInTransactionAsync(innerCt => nodes.DeleteAsync(destination.Id, innerCt), ct).ConfigureAwait(false);
            }
        }

        var node = await blobService
            .AddReferenceAsync(sourceBlob, to, new NodeMeta(source.ContentType, source.Mtime, null), ct)
            .ConfigureAwait(false);

        return new NodeInfo(node, sourceBlob, sourcePartition);
    }

    /// <summary>FS §8.1 / <c>POST /v1/files/link</c>: point a new node at content already stored, without
    /// transferring it. The path rules are an upload's (depth >= 2, parents created, a folder in the way is a
    /// conflict) and an existing live node needs <paramref name="overwrite"/>, whose old reference is removed
    /// first.</summary>
    public async Task<NodeInfo> LinkAsync(VirtualPath path, string sha256, long size, bool overwrite, CancellationToken ct)
    {
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException(path.IsRoot ? "Root" : "FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        var blob = await blobService.FindReusableAsync(sha256, size, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"No stored content matches sha256 '{sha256}' and size {size}.");

        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is a folder.");
            }

            if (!overwrite)
            {
                throw new AlreadyExistsException($"'{path}' already exists.");
            }

            if (string.Equals(existing.BlobId, blob.Id, StringComparison.Ordinal))
            {
                // Already a reference to exactly this blob: re-creating it would drop and re-add the same
                // reference, deleting the object if it happened to be the last one.
                var existingPartition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
                return new NodeInfo(existing, blob, existingPartition);
            }
        }

        await EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);

        if (existing is not null)
        {
            var existingBlob = existing.BlobId is null
                ? null
                : await blobs.GetByIdAsync(existing.BlobId, ct).ConfigureAwait(false);

            if (existingBlob is not null)
            {
                await blobService.RemoveReferenceAsync(existingBlob, existing, ct).ConfigureAwait(false);
            }
            else
            {
                await uow.RunInTransactionAsync(innerCt => nodes.DeleteAsync(existing.Id, innerCt), ct).ConfigureAwait(false);
            }
        }

        var node = await blobService.AddReferenceAsync(blob, path, new NodeMeta(null, null, null), ct).ConfigureAwait(false);
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        return new NodeInfo(node, blob, partition);
    }

    /// <summary>Read per call, never cached: <c>dedup.mode</c> is runtime-tunable (FS §18).</summary>
    private bool IsDedupOn =>
        string.Equals(settings.Current.Dedup.Mode, DedupPolicySelector.ReferenceMode, StringComparison.OrdinalIgnoreCase);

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

        // A non-canonical node's object is not the one sitting at its path — the canonical node's is — so a
        // reference move is pure index work (FS §8.1: "moving or renaming the canonical node moves the object
        // with it", and only that). With no adapter move to overwrite it atomically, an overwritten
        // destination's object always needs the explicit delete below.
        var movesTheObject = sourceBlob is not null && sourcePartition is not null && source.IsCanonical;

        var samePartitionOverwrite = movesTheObject && destinationPartition is not null &&
            string.Equals(sourcePartition!.Id, destinationPartition.Id, StringComparison.Ordinal);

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

        if (!movesTheObject)
        {
            await DeleteOverwrittenDestinationObjectAsync(samePartitionOverwrite, destinationBlob, destinationPartition, oldPath, to, ct).ConfigureAwait(false);
            return sourceBlob is null || sourcePartition is null
                ? await ToNodeInfoAsync(source, ct).ConfigureAwait(false)
                : new NodeInfo(source, sourceBlob, sourcePartition);
        }

        try
        {
            var adapter = await adapters.GetAsync(sourcePartition!, ct).ConfigureAwait(false);
            var newRef = await adapter.MoveAsync(new ProviderRef(sourceBlob!.ProviderRef), to.ToProviderPath(), ct).ConfigureAwait(false);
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

        await DeleteOverwrittenDestinationObjectAsync(samePartitionOverwrite, destinationBlob, destinationPartition, oldPath, to, ct).ConfigureAwait(false);

        return new NodeInfo(source, sourceBlob, sourcePartition);
    }

    /// <summary>Cross-partition overwrite (and any overwrite by a move that never touched the provider at
    /// all — see <c>movesTheObject</c>): the destination's object still exists on its own partition, so clean
    /// it up now that the index has committed and the new content is safely in place. Same-partition
    /// overwrites skip this: the move already replaced the object atomically
    /// (<c>IStorageAdapter.MoveAsync</c>). Best effort by design — the move is committed, and a stray object
    /// is a job for a later milestone's scrub, not a reason to fail.</summary>
    private async Task DeleteOverwrittenDestinationObjectAsync(
        bool samePartitionOverwrite,
        Blob? destinationBlob,
        Partition? destinationPartition,
        string oldPath,
        VirtualPath to,
        CancellationToken ct)
    {
        if (samePartitionOverwrite || destinationBlob is null || destinationPartition is null)
        {
            return;
        }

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

    /// <summary>Removes a single file's reference to its content (DS §8.3), then cleans up the now-possibly
    /// empty provider folder. What that costs physically depends on how many nodes share the blob: the last
    /// reference deletes the object (M1 interim — no trash until M6, so this is a permanent delete, one of
    /// the paths FS §7 allows), the canonical node with references left moves the object to whichever
    /// reference takes over, and a plain reference is index-only. Used by <see cref="DeleteAsync"/> and by
    /// folder delete.</summary>
    private async Task DeleteFileAsync(Node fileNode, CancellationToken ct)
    {
        var blob = fileNode.BlobId is null
            ? null
            : await blobs.GetByIdAsync(fileNode.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null
            ? null
            : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        if (blob is not null)
        {
            await blobService.RemoveReferenceAsync(blob, fileNode, ct).ConfigureAwait(false);
        }
        else
        {
            // A file node with no content of its own (or whose blob row has already gone): only the node row
            // is left to remove.
            await uow.RunInTransactionAsync(
                innerCt => nodes.DeleteAsync(fileNode.Id, innerCt),
                ct).ConfigureAwait(false);
        }

        if (partition is not null)
        {
            var parentPath = VirtualPath.Parse(fileNode.Path).Parent;
            await DeleteFolderIfEmptyBestEffortAsync(parentPath, partition, ct).ConfigureAwait(false);
        }
    }

    /// <summary>An overwritten destination whose blob is ALSO referenced by other live nodes cannot go
    /// through <see cref="PurgeDestinationIndexAsync"/>: deleting the blob row would strand those references,
    /// and deleting the object would destroy content they still point at. Dropping such a destination is a
    /// reference removal (promoting the object to another reference's path when the destination was the
    /// canonical one), which is an adapter move and so cannot live inside the caller's transaction — it
    /// happens here, up front.
    ///
    /// <para>That is the one place the "never touch the destination until the replacement is in place" rule
    /// bends: if the move/copy then fails, the destination path is gone. No bytes are ever lost, though —
    /// another live node still references the blob — so the cost is an index entry, not content.</para>
    ///
    /// <para>Returns true when the destination was removed, i.e. the caller must carry on as if nothing had
    /// been there. A destination holding the blob's LAST reference returns false and keeps the M1 deferred
    /// handling, where its object is only deleted once the new content is committed.</para></summary>
    private async Task<bool> TryRemoveSharedDestinationAsync(Node destination, CancellationToken ct)
    {
        if (destination.Kind != NodeKind.File || destination.BlobId is null)
        {
            return false;
        }

        var blob = await blobs.GetByIdAsync(destination.BlobId, ct).ConfigureAwait(false);
        if (blob is null)
        {
            return false;
        }

        var live = await nodes.ListLiveByBlobAsync(blob.Id, ct).ConfigureAwait(false);
        if (!live.Any(n => !string.Equals(n.Id, destination.Id, StringComparison.Ordinal)))
        {
            return false;
        }

        await blobService.RemoveReferenceAsync(blob, destination, ct).ConfigureAwait(false);
        return true;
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
