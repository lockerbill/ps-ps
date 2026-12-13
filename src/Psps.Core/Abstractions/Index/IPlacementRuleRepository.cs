using Psps.Core.Placement;

namespace Psps.Core.Abstractions.Index;

public interface IPlacementRuleRepository
{
    Task<IReadOnlyList<PlacementRule>> GetAllAsync(CancellationToken ct);

    /// <summary>Atomically replaces every rule. Assigns a new `r_` id to any rule whose <see cref="PlacementRule.Id"/>
    /// is empty, and renumbers <see cref="PlacementRule.Ordinal"/> 0..n-1 in list order.</summary>
    Task ReplaceAllAsync(IReadOnlyList<PlacementRule> rules, CancellationToken ct);
}
