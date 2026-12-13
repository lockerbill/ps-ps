using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class BlobRepository(PspsDbContext db) : IBlobRepository
{
    private const int StreamBatchSize = 500;

    /// <summary>What <see cref="MarkUnseenMissingAsync"/> writes to <c>verify_detail</c>: the rescan walked
    /// the partition and never met this blob's object.</summary>
    private const string MissingDetail = "not found by rescan";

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

    public IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, CancellationToken ct) =>
        StreamByPartitionAsync(partitionId, null, ct);

    public IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, string? afterId, CancellationToken ct) =>
        StreamAsync(db.Blobs.AsNoTracking().Where(b => b.PartitionId == partitionId), afterId, ct);

    public IAsyncEnumerable<Blob> StreamAllAsync(string? afterId, CancellationToken ct) =>
        StreamAsync(db.Blobs.AsNoTracking(), afterId, ct);

    /// <summary>Keyset paging on <c>id</c>: each batch starts strictly after the last id of the one before,
    /// so a long walk never holds a cursor open across the whole table and a caller that stopped can come
    /// back with <paramref name="afterId"/> and carry on where it was.</summary>
    private static async IAsyncEnumerable<Blob> StreamAsync(
        IQueryable<Blob> source,
        string? afterId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var lastId = afterId;

        while (true)
        {
            var query = source;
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

    public async Task<Page<Blob>> ListByVerifyStatusAsync(
        IReadOnlyCollection<VerifyStatus> statuses,
        string? partitionId,
        string? cursor,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(statuses);

        if (statuses.Count == 0)
        {
            return new Page<Blob>([], null);
        }

        var wanted = statuses.ToArray();
        var query = db.Blobs.AsNoTracking().Where(b => wanted.Contains(b.VerifyStatus));

        if (partitionId is not null)
        {
            query = query.Where(b => b.PartitionId == partitionId);
        }

        if (cursor is not null)
        {
            var lastId = Base64UrlCursor.Decode(cursor);
            query = query.Where(b => b.Id.CompareTo(lastId) > 0);
        }

        var items = await query.OrderBy(b => b.Id).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var nextCursor = items.Count == limit ? Base64UrlCursor.Encode(items[^1].Id) : null;
        return new Page<Blob>(items, nextCursor);
    }

    public async Task<IReadOnlyDictionary<VerifyStatus, int>> CountByVerifyStatusAsync(CancellationToken ct)
    {
        var counted = await db.Blobs.AsNoTracking()
            .GroupBy(b => b.VerifyStatus)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Every status, zero included: a caller reporting integrity should not have to know which ones
        // happened to be absent from the table.
        var counts = Enum.GetValues<VerifyStatus>().ToDictionary(status => status, _ => 0);
        foreach (var row in counted)
        {
            counts[row.Status] = row.Count;
        }

        return counts;
    }

    public async Task<long> SumSizeByPartitionAsync(string partitionId, CancellationToken ct) =>
        await db.Blobs.AsNoTracking()
            .Where(b => b.PartitionId == partitionId)
            .SumAsync(b => b.Size, ct)
            .ConfigureAwait(false);

    public async Task<int> MarkUnseenMissingAsync(string partitionId, DateTimeOffset seenBefore, CancellationToken ct)
    {
        var cutoff = seenBefore;

        // `created_at < cutoff` is not a nicety: a rescan takes no path locks, so uploads commit alongside it
        // by design, and a blob created after the walk's listing was taken was never in its reach. Without
        // this clause every such blob (whose last_verified_at is null) would be stamped missing, hidden by
        // adoptMissingAsDeleted, and then re-imported as a duplicate by the next rescan.
        return await db.Blobs
            .Where(b => b.PartitionId == partitionId
                && b.CreatedAt < cutoff
                && (b.LastVerifiedAt == null || b.LastVerifiedAt < cutoff))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(b => b.VerifyStatus, VerifyStatus.Missing)
                    .SetProperty(b => b.VerifyDetail, MissingDetail),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>The compare-and-update behind every verdict (DS §8.7): one UPDATE whose WHERE clause carries
    /// the identity the caller verified, so a blob an overwrite or a migration moved in the meantime is
    /// simply not matched and the stale finding is dropped instead of written.
    ///
    /// <para><c>provider_ref</c> and the provider hash are COALESCEd rather than assigned: a verdict that
    /// carries neither leaves both columns as they are, and a learned hash lands only on a row that has none
    /// — a hash is learned, never corrected (ADR-0016).</para></summary>
    public async Task<bool> TryStampVerdictAsync(BlobVerdict verdict, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(verdict);

        var newRef = verdict.NewProviderRef;
        var learnedHash = verdict.ProviderHash;
        var learnedKind = verdict.ProviderHashKind;

        var rows = await db.Blobs
            .Where(b => b.Id == verdict.BlobId
                && b.PartitionId == verdict.PartitionId
                && b.HolderNodeId == verdict.HolderNodeId
                && b.ProviderRef == verdict.ProviderRef)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(b => b.VerifyStatus, verdict.Status)
                    .SetProperty(b => b.VerifyDetail, verdict.Detail)
                    .SetProperty(b => b.LastVerifiedAt, verdict.VerifiedAt)
                    .SetProperty(b => b.ProviderRef, b => newRef ?? b.ProviderRef)
                    .SetProperty(b => b.ProviderHash, b => b.ProviderHashKind == null ? learnedHash ?? b.ProviderHash : b.ProviderHash)
                    .SetProperty(b => b.ProviderHashKind, b => b.ProviderHashKind ?? learnedKind),
                ct)
            .ConfigureAwait(false);

        return rows > 0;
    }
}
