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
    /// <summary>How long an APPLIED plan is kept after its job has finished (DS §8.6). The expiry sweep
    /// deliberately never touches an applied plan — the job re-reads it on every move, and a rebalance
    /// resumed after a crash can easily outlive the hour — so without a second rule the table would grow one
    /// row per rebalance for ever. A week is long enough for an operator to look back at what a sweep moved
    /// and short enough that the table stays a working set rather than a history.</summary>
    public static readonly TimeSpan AppliedRetention = TimeSpan.FromDays(7);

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
