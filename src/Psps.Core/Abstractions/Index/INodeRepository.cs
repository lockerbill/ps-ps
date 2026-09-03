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

    Task AddAsync(Node node, CancellationToken ct);

    Task UpdateAsync(Node node, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>DS §3.3: UPDATE nodes SET path = new || substr(path, length(old)+1) WHERE path = old OR path LIKE old || '/%'.</summary>
    Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct);

    /// <summary>Path order, batched internally.</summary>
    IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);
}
