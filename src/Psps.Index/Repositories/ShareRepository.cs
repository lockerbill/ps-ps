using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class ShareRepository(PspsDbContext db) : IShareRepository
{
    public async Task AddAsync(Share share, CancellationToken ct)
    {
        db.Shares.Add(share);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task<Share?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Shares.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);

    public async Task<Share?> GetByTokenHashAsync(string tokenHash, CancellationToken ct) =>
        await db.Shares.AsNoTracking().FirstOrDefaultAsync(s => s.TokenHash == tokenHash, ct).ConfigureAwait(false);

    public async Task<Page<Share>> ListAsync(string? cursor, int limit, CancellationToken ct)
    {
        var query = db.Shares.AsNoTracking();

        if (cursor is not null)
        {
            var lastId = Base64UrlCursor.Decode(cursor);
            query = query.Where(s => s.Id.CompareTo(lastId) < 0);
        }

        var items = await query
            .OrderByDescending(s => s.Id)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nextCursor = items.Count == limit ? Base64UrlCursor.Encode(items[^1].Id) : null;
        return new Page<Share>(items, nextCursor);
    }

    /// <summary>Writes <c>revoked_at</c> alone, via one targeted UPDATE outside the change tracker — the
    /// same reason <see cref="TryConsumeDownloadAsync"/> is one. <paramref name="share"/> usually comes from
    /// an <c>AsNoTracking</c> read (<see cref="GetByIdAsync"/>), which can already be behind a concurrent
    /// download's <c>downloads</c>/<c>last_access_at</c>; a whole-row <c>Update</c> would write that stale
    /// snapshot back and silently lose the increment.</summary>
    public async Task UpdateAsync(Share share, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(share);

        await db.Shares
            .Where(s => s.Id == share.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, share.RevokedAt), ct)
            .ConfigureAwait(false);
    }

    /// <summary>One conditional UPDATE, deliberately outside the change tracker: the permit and the count
    /// that spends it are decided by the same statement, so two downloads racing for the last one cannot
    /// both win.</summary>
    public async Task<bool> TryConsumeDownloadAsync(string id, DateTimeOffset now, CancellationToken ct)
    {
        DateTimeOffset? lastAccessAt = now;

        var rows = await db.Shares
            .Where(s => s.Id == id
                && s.RevokedAt == null
                && s.ExpiresAt > now
                && (s.MaxDownloads == null || s.Downloads < s.MaxDownloads))
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Downloads, s => s.Downloads + 1)
                    .SetProperty(s => s.LastAccessAt, lastAccessAt),
                ct)
            .ConfigureAwait(false);

        return rows == 1;
    }
}
