using System.Text.Json;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Placement;

namespace Psps.Index;

/// <summary>Maps between the storage row (<see cref="PlacementRuleRow"/>: one row per rule, JSON text for
/// match/targets) and the domain view (<see cref="PlacementRule"/>) the placement engine and rules API
/// work with (DS §3.2, contracts.md "Placement").</summary>
internal static class PlacementRuleMapper
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static PlacementRule ToDomain(PlacementRuleRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        var match = JsonSerializer.Deserialize<RuleMatch>(row.MatchJson, JsonOptions)
            ?? new RuleMatch(null, null, null, null, null);
        var targets = JsonSerializer.Deserialize<List<RuleTarget>>(row.TargetsJson, JsonOptions) ?? [];

        return new PlacementRule(row.Id, row.Ordinal, row.Name, row.Enabled, match, targets, ParseFallback(row.Fallback));
    }

    /// <summary>Assigns a new `r_` id when <paramref name="rule"/>.Id is empty; <paramref name="ordinal"/>
    /// overrides <paramref name="rule"/>.Ordinal (the repository renumbers 0..n-1 in list order).</summary>
    public static PlacementRuleRow ToRow(PlacementRule rule, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var id = string.IsNullOrEmpty(rule.Id) ? Id.New(Id.Rule) : rule.Id;

        return new PlacementRuleRow
        {
            Id = id,
            Ordinal = ordinal,
            Name = rule.Name,
            Enabled = rule.Enabled,
            MatchJson = JsonSerializer.Serialize(rule.Match, JsonOptions),
            TargetsJson = JsonSerializer.Serialize(rule.Targets, JsonOptions),
            Fallback = FallbackText(rule.Fallback),
        };
    }

    private static string FallbackText(RuleFallback fallback) => fallback switch
    {
        RuleFallback.MostFree => "most-free",
        RuleFallback.Fail => "fail",
        _ => throw new ArgumentOutOfRangeException(nameof(fallback), fallback, "Unknown placement rule fallback."),
    };

    private static RuleFallback ParseFallback(string text) => text switch
    {
        "most-free" => RuleFallback.MostFree,
        "fail" => RuleFallback.Fail,
        _ => throw new FormatException($"Unknown placement rule fallback '{text}'."),
    };
}
