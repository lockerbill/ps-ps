using System.Text.Json;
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

/// <summary>Reference-mode deduplication (DS §8.3, FS §8.1): the bookkeeping that lets several nodes share
/// one physical object.
///
/// <para>The <b>holder rule</b> (DS §3.3): a blob's object always sits at its holder node's mirrored path, and
/// exactly one node per blob is <c>is_canonical</c>. Adding a reference is therefore pure index work; removing
/// one is not, because dropping the canonical node has to move the object to whichever reference takes over.
/// Holder selection is deterministic — the live node with the lexicographically smallest path — so the same
/// removal always promotes the same reference.</para>
///
/// <para>M3 scope: live nodes only. Trash does not exist yet (constraints.md), so removing the last reference
/// is a permanent delete — one of the code paths FS §7 allows to delete a provider object. DS §8.3 cases
/// (b)–(e), which involve trashed nodes, arrive with the trash in M6.</para>
///
/// <para>Every provider call happens OUTSIDE a transaction, and a failed promotion move leaves the index
/// exactly as it was and rethrows: FS §8.1 wants a failed delete rather than a dangling reference.</para></summary>
public sealed class BlobService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    ILogger<BlobService> log) : IDedupPolicy
{
    private const string DefaultContentType = "application/octet-stream";

    public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
        // The repository already restricts the match to a live canonical holder on an active|readonly
        // partition (DS §8.3), which is exactly the reusability rule.
        blobs.FindLiveAsync(sha256, size, ct);

    /// <summary>Creates a non-canonical node at <paramref name="path"/> pointing at
    /// <paramref name="blob"/> and bumps its reference count, in one transaction. Nothing is written to any
    /// provider and the blob's partition keeps its <c>used_bytes</c> — the bytes were counted when the
    /// canonical node was created.
    ///
    /// <para>The parent folder must already exist: every caller runs
    /// <see cref="NamespaceService.EnsureFolderAsync"/> first, outside this transaction, because creating it
    /// here would widen the transaction for no benefit.</para></summary>
    public async Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(meta);

        var parent = path.Parent.IsRoot ? null : await nodes.GetLiveByPathAsync(path.Parent, ct).ConfigureAwait(false);
        if (parent is null && !path.Parent.IsRoot)
        {
            throw new NotFoundException($"'{path.Parent}' does not exist.");
        }

        var now = clock.UtcNow;
        var node = new Node
        {
            Id = Id.New(Id.Node),
            ParentId = parent?.Id,
            Name = path.Name,
            Kind = NodeKind.File,
            Path = path.Value,
            State = NodeState.Live,
            Size = blob.Size,
            ContentType = meta.ContentType ?? DefaultContentType,
            Mtime = meta.Mtime ?? now,
            CreatedAt = now,
            UpdatedAt = now,
            BlobId = blob.Id,
            IsCanonical = false,
            UserMetaJson = meta.UserMeta is null ? null : JsonSerializer.Serialize(meta.UserMeta),
        };

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await nodes.AddAsync(node, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, 1, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Added a reference to blob {BlobId} at {Path}; reference count is now {RefCount}",
            blob.Id,
            path,
            blob.RefCount);

        return node;
    }

    /// <summary>Drops one LIVE node's reference to <paramref name="blob"/> (DS §8.3 case (a) and the
    /// live-only half of the holder rule). Three outcomes:
    ///
    /// <list type="bullet">
    /// <item><b>Last reference</b> — the object is deleted from the provider, then the blob row, the node row
    /// and the partition's <c>used_bytes</c> go in one transaction. Object first, index second: exactly the
    /// M1 permanent-delete ordering this replaces (<c>NamespaceService.DeleteFileAsync</c>), so a provider
    /// that refuses the delete fails the whole operation rather than orphaning the object.</item>
    /// <item><b>A plain reference</b> — index only: the node row goes and the count drops. The object belongs
    /// to the canonical node and is never touched.</item>
    /// <item><b>The canonical node while live references remain</b> — the object moves to the smallest-path
    /// remaining reference FIRST (outside any transaction); only if that succeeds does one transaction flip
    /// <c>is_canonical</c>, repoint <c>provider_ref</c>/<c>holder_node_id</c>, delete the node row and drop the
    /// count. A failed move is compensated by moving the object back and rethrows.</item>
    /// </list></summary>
    public Task RemoveReferenceAsync(Blob blob, Node node, CancellationToken ct) =>
        RemoveReferenceAsync(blob, node, alsoInTransaction: null, ct);

    /// <summary><b>Replace-then-remove.</b> Same as <see cref="RemoveReferenceAsync(Blob, Node, CancellationToken)"/>
    /// except that <paramref name="alsoInTransaction"/> runs as the LAST step inside the very transaction that
    /// removes the reference — the callers that replace a node rather than just deleting it (dedup overwrite,
    /// <c>link --overwrite</c>, a reference copy over an existing file) use it to create the replacement node
    /// there, so the path is never momentarily absent and a failure anywhere before the commit leaves the old
    /// node and its content exactly as they were.
    ///
    /// <para>The consequence for the last-reference case is that the old object can only be deleted AFTER the
    /// commit — deleting it first, as the plain overload does, would destroy the old content before the
    /// replacement existed. That post-commit delete is therefore best effort and logged (a stray object is a
    /// job for a later milestone's scrub), whereas the plain overload keeps the M1 "a refused delete fails the
    /// whole operation" behaviour.</para></summary>
    public async Task RemoveReferenceAsync(Blob blob, Node node, Func<CancellationToken, Task>? alsoInTransaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(node);

        if (node.State != NodeState.Live)
        {
            // Trashed references are DS §8.3 cases (b)-(e), which need the trash slots M6 introduces.
            throw new InvalidOperationException($"Node '{node.Id}' is not live; trashed references arrive with the trash (M6).");
        }

        var survivors = (await nodes.ListLiveByBlobAsync(blob.Id, ct).ConfigureAwait(false))
            .Where(n => !string.Equals(n.Id, node.Id, StringComparison.Ordinal))
            .ToList();

        if (survivors.Count == 0)
        {
            await DeleteLastReferenceAsync(blob, node, alsoInTransaction, ct).ConfigureAwait(false);
            return;
        }

        // The holder is the node the object physically sits under; `is_canonical` is the same fact seen from
        // the node side. Both are checked so a row that has drifted still promotes rather than silently
        // leaving the object under a path that no longer exists.
        var isHolder = node.IsCanonical || string.Equals(blob.HolderNodeId, node.Id, StringComparison.Ordinal);
        if (!isHolder)
        {
            await DropPlainReferenceAsync(blob, node, alsoInTransaction, ct).ConfigureAwait(false);
            return;
        }

        await PromoteAsync(blob, node, survivors[0], alsoInTransaction, ct).ConfigureAwait(false);
    }

    private async Task DeleteLastReferenceAsync(Blob blob, Node node, Func<CancellationToken, Task>? alsoInTransaction, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        var adapter = partition is null ? null : await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        var objectRef = new ProviderRef(blob.ProviderRef);

        // FS §7 lists "permanent delete of a last reference" among the paths allowed to delete a provider
        // object. Plain removal deletes it first, so a provider that refuses fails the whole operation and
        // the index still describes real content (the M1 delete this replaces). A replacing caller cannot
        // afford that order — see the overload's remarks — so its delete waits until after the commit.
        if (adapter is not null && alsoInTransaction is null)
        {
            await adapter.DeleteAsync(objectRef, ct).ConfigureAwait(false);
        }

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                // FK-safe order (nodes.blob_id -> blobs.id, blobs.holder_node_id -> nodes.id): break the
                // node's reference, drop the blob row, then the node row it used to hold.
                node.BlobId = null;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
                await blobs.DeleteAsync(blob.Id, innerCt).ConfigureAwait(false);
                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);

                if (partition is not null)
                {
                    await partitions.AdjustUsedBytesAsync(partition.Id, -blob.Size, innerCt).ConfigureAwait(false);
                }

                if (alsoInTransaction is not null)
                {
                    await alsoInTransaction(innerCt).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        // What actually happened to the object, so a log read during an incident is not misleading: the
        // partition row may be gone (nothing to delete through), and a post-commit delete is best effort.
        var objectOutcome = adapter is null
            ? "its partition is gone, so the object was left in place"
            : "the object was deleted";

        if (adapter is not null && alsoInTransaction is not null)
        {
            try
            {
                await adapter.DeleteAsync(objectRef, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to delete the replaced object for blob {BlobId} at {Path} after its replacement committed", blob.Id, node.Path);
                objectOutcome = "the object could not be deleted and needs the M8 scrub";
            }
        }

        log.LogInformation("Removed the last reference to blob {BlobId} at {Path}; {ObjectOutcome}", blob.Id, node.Path, objectOutcome);
    }

    private async Task DropPlainReferenceAsync(Blob blob, Node node, Func<CancellationToken, Task>? alsoInTransaction, CancellationToken ct)
    {
        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
                await blobs.AdjustRefCountAsync(blob.Id, -1, innerCt).ConfigureAwait(false);

                if (alsoInTransaction is not null)
                {
                    await alsoInTransaction(innerCt).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Removed the reference to blob {BlobId} at {Path}; reference count is now {RefCount} and the object was not touched",
            blob.Id,
            node.Path,
            blob.RefCount);
    }

    private async Task PromoteAsync(Blob blob, Node node, Node newCanonical, Func<CancellationToken, Task>? alsoInTransaction, CancellationToken ct)
    {
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        var target = VirtualPath.Parse(newCanonical.Path).ToProviderPath();

        // Outside every transaction, and BEFORE any index write: if the provider refuses, nothing has
        // changed and the caller's delete/overwrite fails as a whole (FS §8.1 — better a failed delete than
        // a dangling reference).
        var moved = await adapter.MoveAsync(new ProviderRef(blob.ProviderRef), target, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var originalRef = blob.ProviderRef;
        var originalHash = blob.ProviderHash;
        var originalHashKind = blob.ProviderHashKind;

        // Where the object came from, as a PATH the adapter can move back to: `provider_ref` is
        // adapter-specific JSON (a Drive file id, say), not necessarily a location. The holder rule says the
        // object was at the removed node's own mirrored path, which is exactly what a move back needs.
        var originalPath = VirtualPath.Parse(node.Path).ToProviderPath();

        try
        {
            await uow.RunInTransactionAsync(
                async innerCt =>
                {
                    // FK-safe order: the removed node stops referencing the blob, the blob stops naming it as
                    // holder, and only then can the node row go.
                    node.BlobId = null;
                    await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);

                    blob.ProviderRef = moved.Ref.Json;
                    // The promotion's move can rewrite the object on the provider, so the scrub's comparison
                    // value follows it into the same transaction that repoints provider_ref.
                    moved.ApplyTo(blob);
                    blob.HolderNodeId = newCanonical.Id;
                    await blobs.UpdateAsync(blob, innerCt).ConfigureAwait(false);

                    newCanonical.IsCanonical = true;
                    newCanonical.UpdatedAt = now;
                    await nodes.UpdateAsync(newCanonical, innerCt).ConfigureAwait(false);

                    await nodes.DeleteAsync(node.Id, innerCt).ConfigureAwait(false);
                    await blobs.AdjustRefCountAsync(blob.Id, -1, innerCt).ConfigureAwait(false);

                    if (alsoInTransaction is not null)
                    {
                        await alsoInTransaction(innerCt).ConfigureAwait(false);
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The object already moved but the index rolled back, so both paths are now unreadable: the old
            // canonical's row still points at a location that is empty, and the promoted node is still a
            // reference. Put the object back where the (rolled-back) index says it is. Guarded like
            // NamespaceService.MoveFileAsync's compensation — a failure here is genuinely inconsistent and
            // must be logged, but the caller still needs the ORIGINAL exception, not a secondary one.
            blob.HolderNodeId = node.Id;
            blob.ProviderRef = originalRef;
            blob.ProviderHash = originalHash;
            blob.ProviderHashKind = originalHashKind;
            node.BlobId = blob.Id;
            newCanonical.IsCanonical = false;

            try
            {
                await adapter.MoveAsync(moved.Ref, originalPath, CancellationToken.None).ConfigureAwait(false);
                log.LogError(ex, "Promoting {NewCanonical} for blob {BlobId} failed at the index commit; the object was moved back to {OriginalPath}", newCanonical.Path, blob.Id, originalPath);
            }
            catch (Exception compensationEx)
            {
                log.LogError(
                    compensationEx,
                    "Promoting {NewCanonical} for blob {BlobId} failed at the index commit AND the object could not be moved back to {OriginalPath}; the blob is unreadable at both paths and needs manual reconciliation",
                    newCanonical.Path,
                    blob.Id,
                    originalPath);
            }

            throw;
        }

        await RefreshRefCountAsync(blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Promoted {NewCanonical} to canonical for blob {BlobId} after removing {Path}; the object moved with it",
            newCanonical.Path,
            blob.Id,
            node.Path);
    }

    /// <summary>Reads <c>ref_count</c> back after a narrow UPDATE so the caller's snapshot — which is what the
    /// API renders as <c>refCount</c> — reports the committed value rather than a stale one.</summary>
    private async Task RefreshRefCountAsync(Blob blob, CancellationToken ct)
    {
        var stored = await blobs.GetByIdAsync(blob.Id, ct).ConfigureAwait(false);
        if (stored is not null)
        {
            blob.RefCount = stored.RefCount;
        }
    }
}
