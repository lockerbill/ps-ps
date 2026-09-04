using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IBlobRepository
{
    Task<Blob?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Blob blob, CancellationToken ct);

    /// <summary>Writes every column EXCEPT <c>ref_count</c>, which only
    /// <see cref="AdjustRefCountAsync"/> may change — the same rule the partition counters follow, and for
    /// the same reason: a caller's <see cref="Blob"/> snapshot may already be behind a concurrent
    /// reference add or remove.</summary>
    Task UpdateAsync(Blob blob, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>M3 uses this for dedup; implemented now. Joins a live canonical node on an active|readonly partition.</summary>
    Task<Blob?> FindLiveAsync(string sha256, long size, CancellationToken ct);

    /// <summary>One narrow <c>UPDATE blobs SET ref_count = ref_count + @delta WHERE id = @id</c> (DS §8.3).
    /// The only writer of <c>ref_count</c>, so adding and removing references never races through a stale
    /// entity snapshot.</summary>
    Task AdjustRefCountAsync(string id, int delta, CancellationToken ct);

    /// <summary>Batch load by id, for resolving many nodes' blobs in one round trip (e.g. a listing page).
    /// Order is unspecified; missing ids are simply absent from the result.</summary>
    Task<IReadOnlyList<Blob>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>Every blob on a partition, regardless of its holder node's state (live, trashed, or missing),
    /// batched internally. Used by partition force-removal, which must reach blobs whose holder is not live.</summary>
    IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, CancellationToken ct);
}
