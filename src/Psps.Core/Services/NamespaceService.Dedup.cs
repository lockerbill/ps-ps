using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>The dedup-aware half of the namespace (FS §3.3, §8.1, DS §8.3): copying by reference, linking to
/// content already stored, and getting an overwritten destination out of the way when its blob is shared.
///
/// <para>The shape everything here follows is <b>replace-then-remove</b>: the node that takes a path over is
/// created inside the very transaction that removes the one it replaces
/// (<see cref="BlobService.RemoveReferenceAsync(Blob, Node, Func{CancellationToken, Task}, CancellationToken)"/>),
/// so nothing before the commit can leave the path holding neither.</para></summary>
public sealed partial class NamespaceService
{
    /// <summary>FS §8.1 / <c>POST /v1/files/link</c>: point a new node at content already stored, without
    /// transferring it. The path rules are an upload's (depth >= 2, parents created, a folder in the way is a
    /// conflict) and an existing live node needs <paramref name="overwrite"/>, whose old reference is
    /// replaced in one transaction.
    ///
    /// <para><c>Created</c> is false when an existing node was replaced, and also when the path already
    /// referenced this exact blob — that case is a no-op rather than a remove-and-re-add, which for a blob's
    /// last reference would delete the very object the new reference needs.</para>
    ///
    /// <para>The reuse lookup goes through <see cref="IDedupPolicy"/>, so <c>dedup.mode: off</c> (ADR-0013)
    /// makes this a <c>404 BlobNotFound</c> — the answer a client already treats as "upload it instead" —
    /// rather than quietly creating the rescan-unrecoverable references that mode exists to avoid.</para></summary>
    public async Task<(NodeInfo Node, bool Created)> LinkAsync(
        VirtualPath path,
        string sha256,
        long size,
        bool overwrite,
        DateTimeOffset? mtime,
        string? contentType,
        CancellationToken ct)
    {
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException(path.IsRoot ? "Root" : "FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        var blob = await dedupPolicy.FindReusableAsync(sha256, size, ct).ConfigureAwait(false)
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
                var existingPartition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
                return (new NodeInfo(existing, blob, existingPartition), false);
            }
        }

        await EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);

        // The caller's own metadata wins: `psps sync` links a local file whose mtime is the thing the next
        // run compares against (FS §20 scenario 3), and inheriting the holder's would make every later run
        // re-hash it. What the caller does not supply falls back to the canonical node's, rather than
        // inventing "now" and application/octet-stream for content that already has both (DS §3.3).
        var holder = mtime is null || contentType is null
            ? await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false)
            : null;
        var meta = new NodeMeta(contentType ?? holder?.ContentType, mtime ?? holder?.Mtime, null);

        var node = await ReplaceWithReferenceAsync(existing, blob, path, meta, ct).ConfigureAwait(false);
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);

        return (new NodeInfo(node, blob, partition), existing is null);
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
        if (destination is not null && string.Equals(destination.BlobId, sourceBlob.Id, StringComparison.Ordinal))
        {
            // The destination already references exactly this content. Removing that reference and adding it
            // straight back would, when it is the blob's last one, delete the very object the new reference
            // is about to point at — so leave it alone, the way step 7 of the upload pipeline leaves an
            // identical re-upload alone.
            return new NodeInfo(destination, sourceBlob, sourcePartition);
        }

        var meta = new NodeMeta(source.ContentType, source.Mtime, null);
        var node = await ReplaceWithReferenceAsync(destination, sourceBlob, to, meta, ct).ConfigureAwait(false);

        return new NodeInfo(node, sourceBlob, sourcePartition);
    }

    /// <summary>Creates a reference to <paramref name="blob"/> at <paramref name="path"/>, replacing
    /// <paramref name="replaced"/> if there is one. The replacement node is created in the SAME transaction
    /// that drops the old node's reference, so the path never loses its node and a failure before the commit
    /// leaves the old node and its content untouched (any promotion move the removal needs still happens
    /// first, outside the transaction — see <see cref="BlobService.RemoveReferenceAsync(Blob, Node, Func{CancellationToken, Task}, CancellationToken)"/>).</summary>
    private async Task<Node> ReplaceWithReferenceAsync(Node? replaced, Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        if (replaced is null)
        {
            return await blobService.AddReferenceAsync(blob, path, meta, ct).ConfigureAwait(false);
        }

        Node? created = null;
        Func<CancellationToken, Task> add = async innerCt =>
            created = await blobService.AddReferenceAsync(blob, path, meta, innerCt).ConfigureAwait(false);

        var replacedBlob = replaced.BlobId is null
            ? null
            : await blobs.GetByIdAsync(replaced.BlobId, ct).ConfigureAwait(false);

        if (replacedBlob is not null)
        {
            await blobService.RemoveReferenceAsync(replacedBlob, replaced, add, ct).ConfigureAwait(false);
        }
        else
        {
            // A node with no content of its own (or whose blob row has already gone): only the row is in the
            // way, but the replacement still goes in the same transaction.
            await uow.RunInTransactionAsync(
                async innerCt =>
                {
                    await nodes.DeleteAsync(replaced.Id, innerCt).ConfigureAwait(false);
                    await add(innerCt).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }

        return created!;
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

    /// <summary>Read per call, never cached: <c>dedup.mode</c> is runtime-tunable (FS §18).</summary>
    private bool IsDedupOn =>
        string.Equals(settings.Current.Dedup.Mode, DedupPolicySelector.ReferenceMode, StringComparison.OrdinalIgnoreCase);
}
