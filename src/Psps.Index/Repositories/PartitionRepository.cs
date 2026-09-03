using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class PartitionRepository(PspsDbContext db) : IPartitionRepository
{
    public async Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct) =>
        await db.Partitions.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    public async Task<Partition?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Partitions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);

    public async Task<Partition?> GetByNameAsync(string name, CancellationToken ct) =>
        await db.Partitions.AsNoTracking().FirstOrDefaultAsync(p => p.Name == name, ct).ConfigureAwait(false);

    public async Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct) =>
        await db.Partitions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == idOrName || p.Name == idOrName, ct)
            .ConfigureAwait(false);

    public async Task AddAsync(Partition p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);
        db.Partitions.Add(p);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Partition p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);
        db.Partitions.Update(p);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var partition = await db.Partitions.FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        if (partition is null)
        {
            return;
        }

        db.Partitions.Remove(partition);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct) =>
        await db.Partitions
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.UsedBytes, p => p.UsedBytes + delta), ct)
            .ConfigureAwait(false);

    public async Task<int> CountBlobsAsync(string partitionId, CancellationToken ct) =>
        await db.Blobs.AsNoTracking().CountAsync(b => b.PartitionId == partitionId, ct).ConfigureAwait(false);
}
