using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IPartitionRepository
{
    Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct);

    Task<Partition?> GetByIdAsync(string id, CancellationToken ct);

    Task<Partition?> GetByNameAsync(string name, CancellationToken ct);

    Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct);

    Task AddAsync(Partition p, CancellationToken ct);

    Task UpdateAsync(Partition p, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>Single UPDATE.</summary>
    Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct);

    Task<int> CountBlobsAsync(string partitionId, CancellationToken ct);
}
