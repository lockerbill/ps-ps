namespace Psps.Core.Domain;

/// <summary>DS §3.2 "placement_rules" entity: one row per rule. Plain class used directly as an EF entity
/// by Psps.Index. This is the storage shape; <see cref="Psps.Core.Placement.PlacementRule"/> is the domain
/// view Core code (the placement engine, the rules API) actually works with — the mapping between the two
/// (JSON for <c>match_json</c>/<c>targets_json</c>, text for <c>fallback</c>) lives in
/// <c>Psps.Index.PlacementRuleMapper</c>.</summary>
public sealed class PlacementRuleRow
{
    public required string Id { get; set; }

    public int Ordinal { get; set; }

    public required string Name { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Serialised <see cref="Psps.Core.Placement.RuleMatch"/>, camelCase.</summary>
    public required string MatchJson { get; set; }

    /// <summary>Serialised list of <see cref="Psps.Core.Placement.RuleTarget"/>, camelCase.</summary>
    public required string TargetsJson { get; set; }

    /// <summary>"most-free" | "fail".</summary>
    public required string Fallback { get; set; }
}
