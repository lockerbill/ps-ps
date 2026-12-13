namespace Psps.Core.Services.Rebalance;

/// <summary>One planned move (FS §9): a blob and the two partitions it travels between.
/// <paramref name="From"/> and <paramref name="To"/> are partition IDS, not names — a plan outlives a rename,
/// and the job that applies it has to find the same partition an hour later.</summary>
public sealed record RebalanceMove(string BlobId, string From, string To, long Size);

/// <summary>A plan as the API and the CLI see it (FS §9, §13). <paramref name="Id"/> and
/// <paramref name="ExpiresAt"/> are null for a <c>dryRun</c>, which is computed and thrown away rather than
/// stored; <paramref name="AppliedJobId"/> is the <c>rebalance</c> job the plan became, once it has.</summary>
public sealed record RebalancePlanView(
    string? Id,
    string Mode,
    IReadOnlyList<RebalanceMove> Moves,
    long EstimatedBytes,
    DateTimeOffset? ExpiresAt,
    string? AppliedJobId);

/// <summary>What the planner needs to know about one blob: how big it is, where it is, and the live path its
/// holder has — <paramref name="LivePath"/> is null when the holder is TRASHED, which is what tells
/// <see cref="RebalancePlanner.Rules"/> to leave it alone (there is no live path to evaluate a rule against)
/// while <see cref="RebalancePlanner.Even"/> still counts and moves its bytes.</summary>
public sealed record RebalanceBlob(string BlobId, long Size, string PartitionId, string? LivePath);

/// <summary>The two <c>mode</c> values <c>POST /v1/rebalance/plan</c> accepts (FS §9).</summary>
public static class RebalanceModes
{
    public const string Rules = "rules";

    public const string Even = "even";
}
