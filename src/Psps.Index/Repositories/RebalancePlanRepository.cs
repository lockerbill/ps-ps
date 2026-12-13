using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;

namespace Psps.Index.Repositories;

internal sealed class RebalancePlanRepository(PspsDbContext db) : IRebalancePlanRepository
{
    // Local copies so the two "active" states are ordinary constants inside the LINQ tree EF translates.
    private const string ActiveQueued = JobStatus.Queued;
    private const string ActiveRunning = JobStatus.Running;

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

    /// <summary>Two rules in one sweep (DS §8.6). A plan that was never applied goes as soon as it expires —
    /// it is a proposal nobody took up. An APPLIED plan is the job's own record and is kept while the job can
    /// still read it, then swept once the job is terminal and the plan is older than
    /// <see cref="RebalancePlan.AppliedRetention"/>; without that second rule every apply would leave a row
    /// behind for good.</summary>
    public async Task<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now;
        var appliedCutoff = now - RebalancePlan.AppliedRetention;

        return await db.RebalancePlans
            .Where(p =>
                (p.ExpiresAt <= cutoff && p.AppliedJobId == null)
                || (p.AppliedJobId != null
                    && p.CreatedAt <= appliedCutoff
                    && db.Jobs.Any(j =>
                        j.Id == p.AppliedJobId
                        && j.Status != ActiveQueued
                        && j.Status != ActiveRunning)))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }
}
