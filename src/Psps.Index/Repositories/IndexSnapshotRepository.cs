using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class IndexSnapshotRepository(PspsDbContext db) : IIndexSnapshotRepository
{
    public async Task AddAsync(IndexSnapshot snapshot, CancellationToken ct)
    {
        db.IndexSnapshots.Add(snapshot);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    /// <summary><c>id</c> breaks the tie, so two snapshots written in the same millisecond still have one
    /// stable order — which is what the retention sweep needs to pick "the oldest beyond the keep count".</summary>
    public async Task<IReadOnlyList<IndexSnapshot>> ListAsync(string? partitionId, CancellationToken ct)
    {
        var query = db.IndexSnapshots.AsNoTracking();
        if (partitionId is not null)
        {
            query = query.Where(s => s.PartitionId == partitionId);
        }

        return await query
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct) =>
        await db.IndexSnapshots.Where(s => s.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);

    public async Task DeleteByPartitionAsync(string partitionId, CancellationToken ct) =>
        await db.IndexSnapshots.Where(s => s.PartitionId == partitionId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
}
