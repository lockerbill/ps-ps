using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

/// <summary>The <c>rebalance_plans</c> table (DS §3.2). No listing: a plan is fetched by the id
/// <c>POST /v1/rebalance/plan</c> handed out, and the only sweep is expiry.</summary>
public interface IRebalancePlanRepository
{
    Task AddAsync(RebalancePlan plan, CancellationToken ct);

    Task<RebalancePlan?> GetByIdAsync(string id, CancellationToken ct);

    Task UpdateAsync(RebalancePlan plan, CancellationToken ct);

    /// <summary>Deletes every UNAPPLIED plan whose <c>expires_at</c> is at or before <paramref name="now"/>
    /// and returns how many went. An expired plan is not a plan any more — the free space and the rules it was
    /// computed from have moved on.
    ///
    /// <para>A plan with an <c>applied_job_id</c> is kept however long ago it expired: it is that job's record
    /// of the moves it is making, re-read on every attempt, and a <c>rebalance</c> resumed after a crash is
    /// easily older than the hour.</para></summary>
    Task<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken ct);
}
