using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Placement;

namespace Psps.Index.Repositories;

internal sealed class PlacementRuleRepository(PspsDbContext db, IUnitOfWork uow) : IPlacementRuleRepository
{
    public async Task<IReadOnlyList<PlacementRule>> GetAllAsync(CancellationToken ct)
    {
        var rows = await db.PlacementRules.AsNoTracking().OrderBy(r => r.Ordinal).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(PlacementRuleMapper.ToDomain)];
    }

    /// <summary>Deletes every existing rule and inserts the replacement set in one transaction (a failing
    /// insert rolls the delete back too), assigning `r_` ids to new rules and renumbering
    /// <see cref="PlacementRule.Ordinal"/> 0..n-1 in list order.</summary>
    public Task ReplaceAllAsync(IReadOnlyList<PlacementRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);

        return uow.RunInTransactionAsync(
            async innerCt =>
            {
                await db.PlacementRules.ExecuteDeleteAsync(innerCt).ConfigureAwait(false);

                var rows = rules.Select((rule, index) => PlacementRuleMapper.ToRow(rule, index));
                db.PlacementRules.AddRange(rows);
                await db.SaveChangesAsync(innerCt).ConfigureAwait(false);
            },
            ct);
    }
}
