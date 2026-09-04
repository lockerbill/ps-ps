using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IPartitionRepository
{
    Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct);

    Task<Partition?> GetByIdAsync(string id, CancellationToken ct);

    Task<Partition?> GetByNameAsync(string name, CancellationToken ct);

    Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct);

    Task AddAsync(Partition p, CancellationToken ct);

    /// <summary>Writes every column of <paramref name="p"/> EXCEPT the two live counters
    /// (<see cref="Partition.UsedBytes"/> and <see cref="Partition.ReservedBytes"/>), which are always left
    /// at their current database values. Partitions are read detached, so a caller's copy of a counter is
    /// stale the moment a concurrent upload reserves or commits bytes — writing it back would silently undo
    /// that. Change the counters through <see cref="AdjustUsedBytesAsync"/> and
    /// <see cref="IReservationRepository"/> instead.</summary>
    Task UpdateAsync(Partition p, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>Single UPDATE.</summary>
    Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct);

    /// <summary>Records a health-check outcome in one UPDATE touching only <c>health_ok</c>,
    /// <c>health_error</c>, <c>health_checked_at</c> and <c>updated_at</c> — never a whole row, so it is safe
    /// to call while another request is mid-upload on the same partition. When
    /// <paramref name="shrinkCapacityToUsed"/> is set it also assigns <c>capacity_bytes = used_bytes</c>
    /// evaluated in SQL against the CURRENT used bytes (FS §5.4 step 6's capacity shrink after a provider
    /// quota error; the next health check restores the real figure).</summary>
    Task RecordHealthAsync(
        string id,
        bool ok,
        string? error,
        DateTimeOffset checkedAt,
        bool shrinkCapacityToUsed,
        CancellationToken ct);

    /// <summary>Records what the provider reports about the account in one UPDATE touching only
    /// <c>capacity_bytes</c> and <c>provider_used_bytes</c> (FS §4.3: a health check refreshes both). Narrow
    /// for the same reason as <see cref="RecordHealthAsync"/> — it runs while other requests may be mid-upload
    /// on the partition — and deliberately separate from <see cref="Partition.CapacityOverrideBytes"/>, which
    /// is the user's figure and is never touched by a provider reading.</summary>
    Task RecordQuotaAsync(string id, long? capacityBytes, long? providerUsedBytes, CancellationToken ct);

    Task<int> CountBlobsAsync(string partitionId, CancellationToken ct);
}
