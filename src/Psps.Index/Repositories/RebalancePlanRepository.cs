using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class RebalancePlanRepository(PspsDbContext db) : IRebalancePlanRepository
{
    public async Task AddAsync(RebalancePlan plan, CancellationToken ct)
    {
        db.RebalancePlans.Add(plan);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task<RebalancePlan?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.RebalancePlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);

    public async Task UpdateAsync(RebalancePlan plan, CancellationToken ct)
    {
        db.DetachConflicting(plan, static (tracked, incoming) => tracked.Id == incoming.Id);
        db.RebalancePlans.Update(plan);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now;
        return await db.RebalancePlans
            .Where(p => p.ExpiresAt <= cutoff && p.AppliedJobId == null)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }
}
