using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Abstractions.Index;

/// <summary>Every write method persists immediately (SaveChangesAsync); <see cref="IUnitOfWork"/> only groups them.</summary>
public interface INodeRepository
{
    Task<Node?> GetByIdAsync(string id, CancellationToken ct);

    Task<Node?> GetLiveByPathAsync(VirtualPath path, CancellationToken ct);

    Task<IReadOnlyList<Node>> GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct);

    /// <summary>Live only, ORDER BY name (BINARY); parentId null = volumes.</summary>
    Task<Page<Node>> ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct);

    /// <summary>Live only, path-ordered, excludes the root itself.</summary>
    Task<Page<Node>> ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct);

    Task<int> CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);

    Task<bool> HasLiveChildrenAsync(string nodeId, CancellationToken ct);

    /// <summary>Every LIVE node referencing <paramref name="blobId"/>, ordered by path (ordinal/BINARY) —
    /// the deterministic holder order of DS §8.3, so a canonical node's removal always promotes the same
    /// reference.</summary>
    Task<IReadOnlyList<Node>> ListLiveByBlobAsync(string blobId, CancellationToken ct);

    /// <summary>Every node referencing <paramref name="blobId"/> whatever its state (live, trashed or already
    /// missing), ordered by path. Used where a blob row is about to disappear and EVERY referencing node has
    /// to let go of it first — <c>nodes.blob_id -&gt; blobs.id</c> is a non-deferrable RESTRICT FK, so a
    /// reference left behind turns the delete into a constraint violation.</summary>
    Task<IReadOnlyList<Node>> ListByBlobAsync(string blobId, CancellationToken ct);

    Task AddAsync(Node node, CancellationToken ct);

    Task UpdateAsync(Node node, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>DS §3.3: UPDATE nodes SET path = new || substr(path, length(old)+1) WHERE path = old OR path LIKE old || '/%'.</summary>
    Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct);

    /// <summary>Path order, batched internally.</summary>
    IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);
}
