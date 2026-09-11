using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IJobRepository
{
    Task<Job?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Job job, CancellationToken ct);

    Task UpdateAsync(Job job, CancellationToken ct);

    /// <summary>Newest first, ordered by <c>created_at</c> then <c>id</c> descending. Cursor is
    /// base64url(id) of the last item on the previous page.</summary>
    Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct);

    /// <summary>Every <c>queued</c> or <c>running</c> job, OLDEST first (<c>created_at</c> then <c>id</c>
    /// ascending) — the dispatcher's poll (fair, oldest-first scheduling) and the write path's lock lookup
    /// (DS §8.9, FS §3.3) both read this. Unpaged on purpose: the active set is bounded by
    /// <c>jobs.maxConcurrent</c> plus whatever is waiting, not by the size of the job history.</summary>
    Task<IReadOnlyList<Job>> ListActiveAsync(CancellationToken ct);

    /// <summary>Every <c>running</c> job, oldest first. Used by startup recovery, which re-queues the rows a
    /// crash left behind.</summary>
    Task<IReadOnlyList<Job>> ListRunningAsync(CancellationToken ct);

    /// <summary>How many jobs of <paramref name="kind"/> are <c>queued</c> or <c>running</c> — the singleton
    /// check behind <c>EnqueueJob.Singleton</c>.</summary>
    Task<int> CountActiveByKindAsync(string kind, CancellationToken ct);
}
