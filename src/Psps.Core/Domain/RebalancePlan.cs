namespace Psps.Core.Domain;

/// <summary>DS §3.2 "rebalance_plans" entity. Plain class used directly as an EF entity by Psps.Index.
///
/// <para>A plan is a PROPOSAL, not work: <c>POST /v1/rebalance/plan</c> stores one so the operator can look
/// at the moves before <c>POST /v1/rebalance/apply</c> turns them into a job. It therefore expires
/// (<see cref="ExpiresAt"/>) — the placement picture it was computed from goes stale — and records the job it
/// became (<see cref="AppliedJobId"/>), so applying the same plan twice is a conflict rather than a second
/// round of moves.</para></summary>
public sealed class RebalancePlan
{
    public required string Id { get; set; }

    /// <summary>"rules" | "even".</summary>
    public required string Mode { get; set; }

    /// <summary>JSON array of the planned moves (blob id, source partition, target partition, size).</summary>
    public required string MovesJson { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The <c>rebalance</c> job this plan became, or null while it is still only a proposal.</summary>
    public string? AppliedJobId { get; set; }
}
