using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Namespace-wide operations over the index, coordinated with the provider adapter for the file(s)
/// involved (DS §8.2). Folder move/delete's recursive helpers live in <c>NamespaceService.Folders.cs</c>.
///
/// <para>Every operation here is dedup-aware (FS §8.1): a file may share its blob with other nodes, so a
/// delete or an overwrite is a <see cref="TrashService.TrashFileAsync"/> rather than an unconditional object
/// delete, a copy in <c>dedup.mode: reference</c> creates a reference instead of a second object, and moving
/// a non-canonical node is pure index work because its object is not the one at that path.</para>
///
/// <para>Since M6 nothing here deletes a provider object except <c>permanent: true</c>, which goes through
/// <see cref="BlobService.RemoveReferenceAsync"/> (FS §7). Anything that would replace a live file — a move,
/// a copy or a link with <c>overwrite</c> — trashes it FIRST, which is also what frees the provider location
/// the replacement is about to take.</para></summary>
public sealed partial class NamespaceService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    BlobService blobService,
    IDedupPolicy dedupPolicy,
    TrashService trash,
    JobService jobs,
    IPspsSettings settings,
    ILogger<NamespaceService> log)
{
    /// <summary>FS §3.3: every write refuses while a queued or running job holds a lock at, under or above
    /// <paramref name="path"/>. Called first, before any read, any adapter call and any transaction — a
    /// refused write must change nothing at all.</summary>
    private Task EnsureWritableAsync(VirtualPath path, CancellationToken ct) => jobs.EnsureNotLockedAsync(path, ct);

    public async Task<NodeInfo> StatAsync(VirtualPath path, CancellationToken ct)
    {
        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        return await ToNodeInfoAsync(node, ct).ConfigureAwait(false);
    }

    /// <summary>Replaces a node's metadata and nothing else — no adapter call, no blob, no bytes (FS §14.3,
    /// DS §10.2). This is what an S3 <c>CopyObject</c> onto itself with
    /// <c>x-amz-metadata-directive: REPLACE</c> amounts to: the object at the provider is already exactly
    /// right, so re-uploading it would be pure waste.
    ///
    /// <para>A null field on <paramref name="meta"/> means "leave it alone", so a caller that only wants the
    /// mtime refreshed does not have to re-state the content type and the whole metadata set. The write is
    /// one transaction, which for a single row is what keeps the node's <c>updated_at</c> and its metadata
    /// from being seen apart.</para></summary>
    public async Task<NodeInfo> UpdateMetaAsync(VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(meta);

        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                node.ContentType = meta.ContentType ?? node.ContentType;
                node.Mtime = meta.Mtime ?? node.Mtime;
                if (meta.UserMeta is not null)
                {
                    node.UserMetaJson = JsonSerializer.Serialize(meta.UserMeta);
                }

                node.UpdatedAt = clock.UtcNow;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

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

        // A folder that is already there is nothing to create: mkdir -p writes no row, so it cannot conflict
        // with a job's lock and is not asked to. This matters because every upload does mkdir -p on its
        // parents first, and the parent of a locked subtree is an ANCESTOR of a locked prefix — which
        // EnsureNotLockedAsync refuses, rightly, for the destructive shapes (deleting or moving it out from
        // under the job). Without this, one folder job on /photos/2024 would refuse every upload anywhere
        // under /photos.
        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is { Kind: NodeKind.Folder })
        {
            return existing;
        }

        await EnsureWritableAsync(path, ct).ConfigureAwait(false);

        return await uow.RunInTransactionAsync(
            async innerCt => (await FolderTree.EnsureAsync(nodes, clock, path, innerCt).ConfigureAwait(false))!,
            ct).ConfigureAwait(false);
    }

    /// <summary>FS §3.3 move. A file move is synchronous and reports the moved node; a folder move over a
    /// subtree that holds at least one file becomes a <c>folder-move</c> job and reports that instead (REST
    /// answers <c>202</c>) — see <c>NamespaceService.Folders.cs</c>.</summary>
    public async Task<MoveOutcome> MoveAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct)
    {
        await EnsureWritableAsync(from, ct).ConfigureAwait(false);
        await EnsureWritableAsync(to, ct).ConfigureAwait(false);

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

        // ADR-0025: before anything is created, trashed or asked of a provider. The node being moved is
        // excluded, so a case-only rename of a FILE (/x/a.txt -> /x/A.txt) is still a rename; a case-only
        // rename of a FOLDER with content on a case-insensitive partition is not (see the method).
        if (source.Kind == NodeKind.Folder)
        {
            await EnsureNotACaseOnlyFolderRenameAsync(from, to, ct).ConfigureAwait(false);
        }

        await EnsureNoCaseSiblingOnPartitionsOfAsync(source, from, to, excludingNodeId: source.Id, ct).ConfigureAwait(false);

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        if (destination is not null)
        {
            // FS §7: the content being replaced goes to the trash BEFORE anything new lands on the path,
            // which is also what frees the provider location the move below is about to take.
            await trash.TrashFileAsync(destination, TrashReasons.Overwrite, ct).ConfigureAwait(false);

            // Trashing the destination may have promoted the source (it can be the very node the
            // destination's object was moved onto), so the snapshot loaded above is no longer trustworthy.
            source = await nodes.GetLiveByPathAsync(from, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"'{from}' does not exist.");
        }

        return source.Kind == NodeKind.File
            ? new MoveOutcome(await MoveFileAsync(source, to, ct).ConfigureAwait(false), null)
            : await MoveFolderAsync(source, from, to, ct).ConfigureAwait(false);
    }

    /// <summary>FS §3.3 copy. A file copy is synchronous; a folder copy over a subtree that holds at least one
    /// file becomes a <c>folder-copy</c> job with the DESTINATION subtree locked.</summary>
    public async Task<MoveOutcome> CopyAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct)
    {
        await EnsureWritableAsync(to, ct).ConfigureAwait(false);

        var source = await nodes.GetLiveByPathAsync(from, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{from}' does not exist.");

        if (source.Kind == NodeKind.Folder)
        {
            return await CopyFolderRequestAsync(source, from, to, overwrite, ct).ConfigureAwait(false);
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

        // A reference copy writes nothing to the source partition (it only adds an index row), so read-only
        // is no obstacle — the same reason FindLiveAsync happily dedups onto an `active|readonly` partition
        // (FS §8.1). Every other state still is: a copy of content on a disabled or unreachable partition
        // would hand back a node nobody can read.
        var copiesBytes = !IsDedupOn;

        if (copiesBytes && sourcePartition.State == PartitionState.ReadOnly)
        {
            throw new PartitionReadOnlyException($"Partition '{sourcePartition.Name}' is read-only.");
        }

        if (sourcePartition.State != PartitionState.Active &&
            !(!copiesBytes && sourcePartition.State == PartitionState.ReadOnly))
        {
            throw new PartitionUnavailableException(sourcePartition.Name, $"Partition '{sourcePartition.Name}' is {sourcePartition.State}.");
        }

        // ADR-0025. Nothing is excluded: a copy keeps its source, so even the source itself spelled
        // differently only by case would have to share one provider name with the copy.
        await EnsureNoCaseSiblingAsync(sourcePartition, to, excludingNodeId: null, ct).ConfigureAwait(false);

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        if (!copiesBytes)
        {
            return new MoveOutcome(
                await CopyAsReferenceAsync(source, sourceBlob, sourcePartition, to, destination, ct).ConfigureAwait(false),
                null);
        }

        var adapter = await adapters.GetAsync(sourcePartition, ct).ConfigureAwait(false);
        var toProviderPath = to.ToProviderPath();
        var tempPath = to.Parent.ToProviderPath().Combine(Uploads.UploadNames.NewTempName(to.Name));

        // Write the copy to a temp object FIRST — before touching the destination at all — so a failed copy
        // never disturbs whatever currently occupies `to`.
        TransferResult? copiedTemp = null;
        ProviderRef tempRef;
        PutResult? streamedTempResult = null;
        try
        {
            if (adapter.Capabilities.HasFlag(AdapterCapabilities.ServerSideCopy))
            {
                copiedTemp = await adapter.CopyAsync(new ProviderRef(sourceBlob.ProviderRef), tempPath, ct).ConfigureAwait(false);
                tempRef = copiedTemp.Ref;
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

        // Nothing at the destination is touched until the replacement is ready: the copy is complete under a
        // temp name first, and only then does the destination's previous content go to the trash (FS §7 —
        // in the trash BEFORE the new object is committed). A failed trash leaves the destination exactly as
        // it was, with the temp object cleaned up.
        if (destination is not null)
        {
            try
            {
                await trash.TrashFileAsync(destination, TrashReasons.Overwrite, ct).ConfigureAwait(false);
            }
            catch
            {
                await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
                throw;
            }

            destination = null;

            // Trashing it may have promoted the shared object onto the SOURCE's path, changing provider_ref.
            sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
                ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
        }

        TransferResult movedFinal;
        try
        {
            movedFinal = await adapter.MoveAsync(tempRef, toProviderPath, ct).ConfigureAwait(false);
        }
        catch
        {
            // Nothing is lost, but the destination is NOT where it was: for an overwrite, the block above
            // has already put its previous content in the trash (FS §7 — in the trash before the new object
            // is committed), so `to` is now empty and that content is recoverable as a trash entry. The
            // temp object is the only thing to clean up; the index rows of the destination were never
            // purged, so nothing dangles either way.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        var putResult = streamedTempResult is null
            ? new PutResult(movedFinal.Ref, sourceBlob.Size, sourceBlob.Md5, sourceBlob.Sha256, sourceBlob.ProviderHash, sourceBlob.ETag, sourceBlob.ProviderHashKind)
            : streamedTempResult with { Ref = movedFinal.Ref };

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

        // ... unless one of the two transfers that built this object rewrote it on the provider. Oldest
        // applied first so the newest wins: the source -> temp copy touched the bytes, then the temp ->
        // final move touched them again, and only the last one describes what is at `to` now (TransferHash).
        copiedTemp?.ApplyTo(newBlob);
        movedFinal.ApplyTo(newBlob);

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

        return new MoveOutcome(new NodeInfo(newNode!, newBlob, sourcePartition), null);
    }

    /// <summary>The folder half of <see cref="CopyAsync"/>: the path rules a folder destination has (which are
    /// not a file's — a folder may be copied to a whole new volume), then the enqueue decision in
    /// <c>NamespaceService.Folders.cs</c>.</summary>
    private async Task<MoveOutcome> CopyFolderRequestAsync(Node source, VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct)
    {
        if (to.IsRoot)
        {
            throw new InvalidPathException("Root", "Cannot copy to the root.");
        }

        if (from.Equals(to))
        {
            throw new ConflictException($"'{from}' and '{to}' are the same path.");
        }

        if (from.IsAncestorOf(to))
        {
            throw new ConflictException($"Cannot copy '{from}' into its own subtree.");
        }

        var destination = await nodes.GetLiveByPathAsync(to, ct).ConfigureAwait(false);
        if (destination is not null)
        {
            // Merging two folders is not a copy, it is a reconciliation, and nothing in FS §3.3 says which
            // side wins per file — so it is refused rather than guessed at.
            if (destination.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{to}' is an existing folder.");
            }

            if (!overwrite)
            {
                throw new AlreadyExistsException($"'{to}' already exists.");
            }
        }

        // ADR-0025, before the overwrite below trashes anything: every partition the copied files live on
        // (each file is copied on its own partition) must be free of a case-only sibling at the target.
        await EnsureNoCaseSiblingOnPartitionsOfAsync(source, from, to, excludingNodeId: null, ct).ConfigureAwait(false);

        if (destination is not null)
        {
            // FS §7: the file standing where the folder is about to be goes to the trash first.
            await trash.TrashFileAsync(destination, TrashReasons.Overwrite, ct).ConfigureAwait(false);
        }

        if (!to.Parent.IsRoot)
        {
            await EnsureFolderAsync(to.Parent, ct).ConfigureAwait(false);
        }

        return await CopyFolderAsync(from, to, ct).ConfigureAwait(false);
    }

    /// <summary>M1 runs this synchronously and without checkpointing. The index path is rewritten first, then
    /// the provider object is moved, then <c>provider_ref</c> is updated — three steps that no single
    /// transaction can span (a transaction must never wrap an adapter call), so a crash between them leaves
    /// the index and the provider briefly disagreeing: an adapter failure is compensated below, but a
    /// process death is not. M6 converts this whole synchronous path into a checkpointed, resumable,
    /// lock-guarded job (DS §8.2) that can compensate correctly.
    ///
    /// <para>An overwritten destination is already gone by the time this runs — <see cref="MoveAsync"/>
    /// trashed it (FS §7), which is also what freed the provider location — so there is no destination
    /// object to delete afterwards and none to restore if the move fails.</para></summary>
    private async Task<NodeInfo> MoveFileAsync(Node source, VirtualPath to, CancellationToken ct)
    {
        var oldParentId = source.ParentId;
        var oldName = source.Name;
        var oldPath = source.Path;

        Blob? sourceBlob = null;
        Partition? sourcePartition = null;
        if (source.BlobId is not null)
        {
            sourceBlob = await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false)
                ?? throw new BlobNotFoundException($"Blob '{source.BlobId}' not found.");
            sourcePartition = await partitions.GetByIdAsync(sourceBlob.PartitionId, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Partition '{sourceBlob.PartitionId}' not found.");
        }

        // A non-canonical node's object is not the one sitting at its path — the canonical node's is — so a
        // reference move is pure index work (FS §8.1: "moving or renaming the canonical node moves the object
        // with it", and only that).
        var movesTheObject = sourceBlob is not null && sourcePartition is not null && source.IsCanonical;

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

        if (!movesTheObject)
        {
            return sourceBlob is null || sourcePartition is null
                ? await ToNodeInfoAsync(source, ct).ConfigureAwait(false)
                : new NodeInfo(source, sourceBlob, sourcePartition);
        }

        try
        {
            var adapter = await adapters.GetAsync(sourcePartition!, ct).ConfigureAwait(false);
            var renamed = await adapter.MoveAsync(new ProviderRef(sourceBlob!.ProviderRef), to.ToProviderPath(), ct).ConfigureAwait(false);
            sourceBlob.ProviderRef = renamed.Ref.Json;
            renamed.ApplyTo(sourceBlob);
            await blobs.UpdateAsync(sourceBlob, ct).ConfigureAwait(false);
        }
        catch
        {
            // Compensate: the object never moved on the provider, so put the source's path back. The
            // compensation is itself guarded — if it fails, the index is genuinely inconsistent and that must
            // be logged, but the caller still needs the ORIGINAL adapter failure, not a secondary bookkeeping
            // error that would hide it.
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
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception compensationEx)
            {
                log.LogError(
                    compensationEx,
                    "Failed to compensate the index after the provider move of {From} to {To} failed; the source's path may be inconsistent with the provider and needs manual reconciliation",
                    oldPath,
                    to);
            }

            // Rethrows the original adapter failure, stack trace intact — never the compensation's.
            throw;
        }

        return new NodeInfo(source, sourceBlob, sourcePartition);
    }

    /// <summary>Deletes one file (FS §7), then cleans up the now-possibly empty provider folder.
    ///
    /// <para>Ordinarily the node is TRASHED: the row stays with <c>state = trashed</c> and its object moves
    /// into <c>.psps-trash/</c> or is promoted to another live reference (DS §8.3 (a)/(b)), and nothing is
    /// deleted from any provider. <paramref name="permanent"/> (<c>admin</c> scope, FS §7) skips the trash:
    /// that is a reference removal, where the LAST reference really does delete the object — one of the
    /// paths FS §7 enumerates.</para></summary>
    private async Task DeleteFileAsync(Node fileNode, bool permanent, CancellationToken ct)
    {
        var parentPath = VirtualPath.Parse(fileNode.Path).Parent;
        var partition = await RemoveFileAsync(fileNode, permanent, ct).ConfigureAwait(false);

        if (partition is not null)
        {
            await DeleteFolderIfEmptyBestEffortAsync(parentPath, partition, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Removes ONE file from the live tree and reports the partition its content lived on (null when
    /// it had none). Shared with <c>FolderDeleteJob</c>, which must not pay a
    /// <c>DeleteFolderIfEmptyAsync</c> round trip per file: a folder job cleans the whole subtree's provider
    /// folders once, at the end, deepest-first.</summary>
    internal async Task<Partition?> RemoveFileAsync(Node fileNode, bool permanent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileNode);

        var blob = fileNode.BlobId is null
            ? null
            : await blobs.GetByIdAsync(fileNode.BlobId, ct).ConfigureAwait(false);
        var partition = blob is null
            ? null
            : await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        if (!permanent)
        {
            await trash.TrashFileAsync(fileNode, TrashReasons.Delete, ct).ConfigureAwait(false);
        }
        else if (blob is not null)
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

        return partition;
    }

    /// <summary>ADR-0025: a case-only rename of a folder (<c>/vol/a</c> -> <c>/vol/A</c>: same parent, names
    /// equal after NFC under <see cref="StringComparison.OrdinalIgnoreCase"/>) is refused with a
    /// <see cref="ConflictException"/> when any file in the folder's subtree lives on a partition whose adapter
    /// does not set <see cref="AdapterCapabilities.CaseSensitive"/>. The adapter contract has no folder move: a
    /// folder move moves its files one by one, and such a provider resolves <c>vol/A</c> to the existing
    /// <c>vol/a</c>, so the provider folder would keep its old spelling while the index says <c>/vol/A</c> —
    /// and the upload guard would then refuse every write into it. An empty folder, or one whose content lives
    /// only on case-sensitive partitions, has no such problem and may be renamed. A user who wants the new
    /// spelling renames through a temporary name (<c>/vol/a</c> -> <c>/vol/tmp</c> -> <c>/vol/A</c>).</summary>
    private async Task EnsureNotACaseOnlyFolderRenameAsync(VirtualPath from, VirtualPath to, CancellationToken ct)
    {
        if (!from.Parent.Equals(to.Parent) ||
            !string.Equals(Nfc.Of(from.Name), Nfc.Of(to.Name), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var partitionId in await nodes.ListPartitionIdsUnderAsync(from, ct).ConfigureAwait(false))
        {
            var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false);
            if (partition is not null && !await IsCaseSensitiveAsync(partition, ct).ConfigureAwait(false))
            {
                throw new ConflictException(
                    $"'{from}' cannot be renamed to '{to}': the names differ only by letter case, and content under it lives on partition '{partition.Name}', whose provider matches names case-insensitively and cannot rename a folder in place. Rename it through a temporary name instead.");
            }
        }
    }

    /// <summary>ADR-0025 for a move or copy of <paramref name="source"/>: runs <see cref="EnsureNoCaseSiblingAsync"/>
    /// for every partition the operation will touch at <paramref name="to"/>. For a file that is its blob's
    /// partition (a file with no content has no object anywhere, so nothing to collide); for a folder, every
    /// partition a live file under <paramref name="from"/> lives on — a folder with no files under it is pure
    /// index work and puts nothing on any provider.</summary>
    private async Task EnsureNoCaseSiblingOnPartitionsOfAsync(
        Node source,
        VirtualPath from,
        VirtualPath to,
        string? excludingNodeId,
        CancellationToken ct)
    {
        IReadOnlyList<string> partitionIds;
        if (source.Kind == NodeKind.File)
        {
            var blob = source.BlobId is null ? null : await blobs.GetByIdAsync(source.BlobId, ct).ConfigureAwait(false);
            if (blob is null)
            {
                return;
            }

            partitionIds = [blob.PartitionId];
        }
        else
        {
            partitionIds = await nodes.ListPartitionIdsUnderAsync(from, ct).ConfigureAwait(false);
        }

        foreach (var partitionId in partitionIds)
        {
            var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false);
            if (partition is not null)
            {
                await EnsureNoCaseSiblingAsync(partition, to, excludingNodeId, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>ADR-0025: the Core case guard. A partition whose adapter does not set
    /// <see cref="AdapterCapabilities.CaseSensitive"/> matches names case-insensitively, so it cannot hold
    /// <c>report.txt</c> beside <c>Report.txt</c> even though ps-ps' tree can. Walks every segment of
    /// <paramref name="target"/> from the volume down and, at each level, looks through the INDEX's live
    /// children of the parent for a different node whose name equals the segment after NFC under
    /// <see cref="StringComparison.OrdinalIgnoreCase"/> but not ordinally. Such a sibling is a conflict when it
    /// occupies <paramref name="partition"/> — a file whose blob lives there, or a folder with at least one
    /// live file there — and the operation is refused with a <see cref="ConflictException"/> before anything
    /// is created, trashed or asked of a provider. A sibling on a different partition is a different provider
    /// namespace and is no conflict. <paramref name="excludingNodeId"/> (the node being moved) never counts,
    /// which is what keeps a case-only rename of the node itself a rename.
    ///
    /// <para>Index-only by design: no adapter <c>StatAsync</c> fallback. What the index does not know (an
    /// object put on the provider behind ps-ps' back) is still caught by the adapters' own refusal of a
    /// case-only occupant, which now answers <c>409</c> as well (FS §15).</para></summary>
    private async Task EnsureNoCaseSiblingAsync(Partition partition, VirtualPath target, string? excludingNodeId, CancellationToken ct)
    {
        if (await IsCaseSensitiveAsync(partition, ct).ConfigureAwait(false))
        {
            return;
        }

        string? parentId = null;
        foreach (var segment in target.Segments)
        {
            var folded = Nfc.Of(segment);
            Node? exact = null;
            string? cursor = null;
            do
            {
                var page = await nodes.ListChildrenAsync(parentId, cursor, SubtreePageSize, ct).ConfigureAwait(false);
                foreach (var child in page.Items)
                {
                    if (string.Equals(child.Name, segment, StringComparison.Ordinal))
                    {
                        exact = child;
                        continue;
                    }

                    if (string.Equals(child.Id, excludingNodeId, StringComparison.Ordinal) ||
                        !string.Equals(Nfc.Of(child.Name), folded, StringComparison.OrdinalIgnoreCase) ||
                        !await OccupiesPartitionAsync(child, partition.Id, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    throw new ConflictException(
                        $"'{target}' differs only by letter case from the existing '{child.Path}' on partition '{partition.Name}', whose provider matches names case-insensitively.");
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);

            // Nothing below a level that does not exist (or is a file) can exist either.
            if (exact is not { Kind: NodeKind.Folder })
            {
                return;
            }

            parentId = exact.Id;
        }
    }

    /// <summary>Whether <paramref name="partition"/>'s adapter sets <see cref="AdapterCapabilities.CaseSensitive"/>.
    /// An adapter that cannot be built right now counts as case-INSENSITIVE — the safe default, the same one
    /// LocalFs' own probe falls back to — because the guard that follows reads only the index and can never
    /// do harm beyond a refusal; the operation itself will meet the unreachable partition soon enough.</summary>
    private async Task<bool> IsCaseSensitiveAsync(Partition partition, CancellationToken ct)
    {
        try
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            return adapter.Capabilities.HasFlag(AdapterCapabilities.CaseSensitive);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug(ex, "Could not build the adapter for partition {Partition}; treating it as case-insensitive", partition.Name);
            return false;
        }
    }

    /// <summary>Whether <paramref name="node"/> has anything on <paramref name="partitionId"/>'s provider:
    /// a file whose blob lives there, or a folder holding at least one live file there.</summary>
    private async Task<bool> OccupiesPartitionAsync(Node node, string partitionId, CancellationToken ct)
    {
        if (node.Kind == NodeKind.File)
        {
            var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
            return blob is not null && string.Equals(blob.PartitionId, partitionId, StringComparison.Ordinal);
        }

        var under = await nodes.ListPartitionIdsUnderAsync(VirtualPath.Parse(node.Path), ct).ConfigureAwait(false);
        return under.Contains(partitionId, StringComparer.Ordinal);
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
