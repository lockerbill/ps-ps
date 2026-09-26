using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IJobRepository
{
    Task<Job?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Job job, CancellationToken ct);

    Task UpdateAsync(Job job, CancellationToken ct);

    /// <summary>The two columns a HANDLER owns, and nothing else (DS §8.9): <c>progress_json</c> and
    /// <c>checkpoint_json</c>, written straight onto the row rather than through the handler's in-memory
    /// snapshot of it.
    ///
    /// <para>A whole-row <see cref="UpdateAsync"/> from a handler is a lost update waiting to happen: the row
    /// also carries <c>cancel_requested</c>, which <see cref="Psps.Core.Jobs.JobService.CancelAsync"/> sets
    /// from another scope while the handler is working, and writing the snapshot back would stamp it to false
    /// again. Handlers still poll the flag just before checkpointing — that is cheap and catches the common
    /// case early — but only this narrow write makes a cancel landing INSIDE that window safe.</para></summary>
    Task UpdateProgressAsync(string id, string? progressJson, string? checkpointJson, CancellationToken ct);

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
    /// check behind <see cref="Psps.Core.Jobs.JobKinds.Singletons"/>.</summary>
    Task<int> CountActiveByKindAsync(string kind, CancellationToken ct);

    /// <summary>One row per (<c>kind</c>, <c>status</c>) pair that has any jobs, with how many — a single
    /// <c>GROUP BY</c> over the whole table, for the <c>psps_jobs{kind,status}</c> gauge (DS §13). Pairs with
    /// no rows are absent, not zero.</summary>
    Task<IReadOnlyList<JobCount>> CountByKindAndStatusAsync(CancellationToken ct);

    /// <summary>Moves a job from <paramref name="fromStatus"/> to <paramref name="toStatus"/> ONLY if it is
    /// still in <paramref name="fromStatus"/>, applying <paramref name="mutate"/> (timestamps, flags) in the
    /// same write. Returns the updated row, or null when the row is gone or has moved on — the caller lost
    /// the race and must re-read.
    ///
    /// <para>This is what keeps "cancel a queued job" and "start a queued job" from clobbering each other:
    /// both are read-modify-writes on the same row from different threads, and only a conditional write can
    /// let exactly one of them win (DS §8.9).</para></summary>
    Task<Job?> TryTransitionAsync(string id, string fromStatus, string toStatus, Action<Job>? mutate, CancellationToken ct);
}

/// <summary>How many jobs of <see cref="Kind"/> are in <see cref="Status"/> (<see cref="IJobRepository.CountByKindAndStatusAsync"/>).</summary>
public sealed record JobCount(string Kind, string Status, int Count);
