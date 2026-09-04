using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class BlobRepository(PspsDbContext db) : IBlobRepository
{
    private const int StreamBatchSize = 500;

    public async Task<Blob?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Blobs.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false);

    public async Task AddAsync(Blob blob, CancellationToken ct)
    {
        db.Blobs.Add(blob);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    /// <summary><c>ref_count</c> is excluded from every entity write so <see cref="AdjustRefCountAsync"/>
    /// stays its only writer (see <see cref="IBlobRepository.UpdateAsync"/>): a caller updating
    /// <c>provider_ref</c> after a canonical promotion must not push back the reference count its own
    /// snapshot happened to carry.</summary>
    public async Task UpdateAsync(Blob blob, CancellationToken ct)
    {
        db.DetachConflicting(blob, static (tracked, incoming) => tracked.Id == incoming.Id);
        var entry = db.Blobs.Update(blob);
        entry.Property(x => x.RefCount).IsModified = false;
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task AdjustRefCountAsync(string id, int delta, CancellationToken ct) =>
        await db.Blobs
            .Where(b => b.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(b => b.RefCount, b => b.RefCount + delta), ct)
            .ConfigureAwait(false);

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var blob = await db.Blobs.FirstOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false);
        if (blob is null)
        {
            return;
        }

        db.Blobs.Remove(blob);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A blob whose holder node is live and canonical, and whose partition is active or read-only
    /// (M3 dedup lookup; implemented now per the M1 contract).</summary>
    public async Task<Blob?> FindLiveAsync(string sha256, long size, CancellationToken ct) =>
        await (
            from blob in db.Blobs.AsNoTracking()
            where blob.Sha256 == sha256 && blob.Size == size
            join node in db.Nodes.AsNoTracking() on blob.HolderNodeId equals node.Id
            join partition in db.Partitions.AsNoTracking() on blob.PartitionId equals partition.Id
            where node.State == NodeState.Live
                  && node.IsCanonical
                  && (partition.State == PartitionState.Active || partition.State == PartitionState.ReadOnly)
            orderby blob.Id
            select blob
        ).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Blob>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var values = ids.ToArray();
        return await db.Blobs.AsNoTracking()
            .Where(b => values.Contains(b.Id))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, [EnumeratorCancellation] CancellationToken ct)
    {
        string? lastId = null;

        while (true)
        {
            var query = db.Blobs.AsNoTracking().Where(b => b.PartitionId == partitionId);
            if (lastId is not null)
            {
                var boundary = lastId;
                query = query.Where(b => b.Id.CompareTo(boundary) > 0);
            }

            var batch = await query.OrderBy(b => b.Id).Take(StreamBatchSize).ToListAsync(ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var blob in batch)
            {
                yield return blob;
            }

            lastId = batch[^1].Id;
            if (batch.Count < StreamBatchSize)
            {
                yield break;
            }
        }
    }
}
