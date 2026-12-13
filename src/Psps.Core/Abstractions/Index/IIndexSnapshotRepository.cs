using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

/// <summary>The <c>index_snapshots</c> table (DS §3.2): where copies of the index were left, newest first.</summary>
public interface IIndexSnapshotRepository
{
    Task AddAsync(IndexSnapshot snapshot, CancellationToken ct);

    /// <summary>Newest first (<c>created_at</c> then <c>id</c> descending). <paramref name="partitionId"/>
    /// null means every partition — what <c>GET /v1/index/snapshots</c> shows; a partition id is what the
    /// retention sweep counts, since <c>index.snapshotsToKeep</c> is per partition.</summary>
    Task<IReadOnlyList<IndexSnapshot>> ListAsync(string? partitionId, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    Task DeleteByPartitionAsync(string partitionId, CancellationToken ct);
}
