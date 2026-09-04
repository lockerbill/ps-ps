using Psps.Core.Paths;

namespace Psps.Core.Placement;

/// <summary>FS §5.3 placement rule. <see cref="Ordinal"/> defines evaluation order (ascending);
/// gaps are allowed.</summary>
public sealed record PlacementRule(
    string Id,
    int Ordinal,
    string Name,
    bool Enabled,
    RuleMatch Match,
    IReadOnlyList<RuleTarget> Targets,
    RuleFallback Fallback);

/// <summary>All present conditions must hold (AND). See FS §5.4/§5.5 for matching semantics.</summary>
public sealed record RuleMatch(
    string? PathPrefix,
    string? PathGlob,
    IReadOnlyList<string>? Extensions,
    long? MinSize,
    long? MaxSize);

/// <summary>Exactly one of <see cref="Partition"/> (id or name) / <see cref="Tag"/> is set.</summary>
public sealed record RuleTarget(string? Partition, string? Tag);

/// <summary>JSON "most-free" | "fail".</summary>
public enum RuleFallback
{
    MostFree,
    Fail,
}

public sealed record PlacementRequest(VirtualPath Path, long? Size, string? OverridePartition, string? ExcludePartitionId);

public sealed record Candidate(PartitionSnapshot Partition, long? FreeBytes);

/// <summary>Reason is one of: "state &lt;state&gt;", "excluded", "free X &lt; Y" (IEC units), or
/// "not a target of rule &lt;name&gt;" (only emitted for a rule/override with <see cref="RuleFallback.Fail"/>).</summary>
public sealed record Rejected(PartitionSnapshot Partition, string Reason);

/// <summary><see cref="MatchedRule"/> is null for the built-in default (no rule matched) and for an
/// <see cref="PlacementRequest.OverridePartition"/> request (synthetic rule, not a named one).</summary>
public sealed record PlacementResult(PlacementRule? MatchedRule, IReadOnlyList<Candidate> Candidates, IReadOnlyList<Rejected> Rejected);
