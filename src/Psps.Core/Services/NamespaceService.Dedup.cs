using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>The dedup-aware half of the namespace (FS §3.3, §8.1, DS §8.3): copying by reference and
/// linking to content already stored.
///
/// <para>The shape everything here follows since M6 is <b>trash-then-replace</b>: whatever occupied the path
/// goes to the trash first (<see cref="TrashService.TrashFileAsync"/>) and the new reference is created
/// afterwards, so a failure in between costs an index entry and never any bytes — the previous content is
/// already safely in the trash (FS §7).</para></summary>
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

    /// <summary>Creates a reference to <paramref name="blob"/> at <paramref name="path"/>, trashing
    /// <paramref name="replaced"/> first if there is one (FS §7: the previous content of an overwritten path
    /// goes to the trash, and it goes there BEFORE the replacement is committed, so a failure in between
    /// costs an index entry and never any bytes).
    ///
    /// <para>The caller has already ruled out the case where <paramref name="replaced"/> references
    /// <paramref name="blob"/> itself — <see cref="LinkAsync"/> and <see cref="CopyAsReferenceAsync"/> both
    /// return early for it — so the trash can never take away the object the new reference needs.</para></summary>
    private async Task<Node> ReplaceWithReferenceAsync(Node? replaced, Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        if (replaced is not null)
        {
            await trash.TrashFileAsync(replaced, TrashReasons.Overwrite, ct).ConfigureAwait(false);
        }

        return await blobService.AddReferenceAsync(blob, path, meta, ct).ConfigureAwait(false);
    }

    /// <summary>Read per call, never cached: <c>dedup.mode</c> is runtime-tunable (FS §18).</summary>
    private bool IsDedupOn =>
        string.Equals(settings.Current.Dedup.Mode, DedupPolicySelector.ReferenceMode, StringComparison.OrdinalIgnoreCase);
}
