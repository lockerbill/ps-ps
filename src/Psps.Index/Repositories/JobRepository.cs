using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;

namespace Psps.Index.Repositories;

internal sealed class JobRepository(PspsDbContext db) : IJobRepository
{
    // Local copies so the two "active" states are ordinary constants inside the LINQ trees EF translates.
    private const string ActiveQueued = JobStatus.Queued;
    private const string ActiveRunning = JobStatus.Running;

    public async Task<Job?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct).ConfigureAwait(false);

    public async Task AddAsync(Job job, CancellationToken ct)
    {
        db.Jobs.Add(job);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Job job, CancellationToken ct)
    {
        db.Jobs.Update(job);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Job>> ListActiveAsync(CancellationToken ct) =>
        await db.Jobs.AsNoTracking()
            .Where(j => j.Status == ActiveQueued || j.Status == ActiveRunning)
            .OrderBy(j => j.CreatedAt)
            .ThenBy(j => j.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Job>> ListRunningAsync(CancellationToken ct) =>
        await db.Jobs.AsNoTracking()
            .Where(j => j.Status == ActiveRunning)
            .OrderBy(j => j.CreatedAt)
            .ThenBy(j => j.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task<int> CountActiveByKindAsync(string kind, CancellationToken ct) =>
        await db.Jobs.AsNoTracking()
            .CountAsync(j => j.Kind == kind && (j.Status == ActiveQueued || j.Status == ActiveRunning), ct)
            .ConfigureAwait(false);

    /// <summary>Newest first: `ORDER BY created_at DESC, id DESC`. The cursor is base64url(id) of the last
    /// item on the previous page; its `created_at` is looked up so the boundary can be expressed as a tuple
    /// comparison against the same ordering.</summary>
    public async Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct)
    {
        var query = db.Jobs.AsNoTracking();
        var filtered = (IQueryable<Job>)query;

        if (status is not null)
        {
            filtered = filtered.Where(j => j.Status == status);
        }

        if (kind is not null)
        {
            filtered = filtered.Where(j => j.Kind == kind);
        }

        if (cursor is not null)
        {
            var lastId = Base64UrlCursor.Decode(cursor);
            var last = await query
                .Where(j => j.Id == lastId)
                .Select(j => new { j.CreatedAt, j.Id })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (last is not null)
            {
                var lastCreatedAt = last.CreatedAt;
                var lastJobId = last.Id;
                filtered = filtered.Where(j =>
                    j.CreatedAt < lastCreatedAt ||
                    (j.CreatedAt == lastCreatedAt && j.Id.CompareTo(lastJobId) < 0));
            }
        }

        var items = await filtered
            .OrderByDescending(j => j.CreatedAt)
            .ThenByDescending(j => j.Id)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nextCursor = items.Count == limit ? Base64UrlCursor.Encode(items[^1].Id) : null;
        return new Page<Job>(items, nextCursor);
    }
}
