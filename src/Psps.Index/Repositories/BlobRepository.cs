using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class BlobRepository(PspsDbContext db) : IBlobRepository
{
    public async Task<Blob?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Blobs.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false);

    public async Task AddAsync(Blob blob, CancellationToken ct)
    {
        db.Blobs.Add(blob);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Blob blob, CancellationToken ct)
    {
        db.Blobs.Update(blob);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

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
            select blob
        ).FirstOrDefaultAsync(ct).ConfigureAwait(false);
}
