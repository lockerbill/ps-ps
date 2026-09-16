using System.Text.Json;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Placement;
using Psps.Core.Services.Rebalance;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>What sits behind <c>POST /v1/rebalance/plan</c>, <c>GET /v1/rebalance/plans/{id}</c> and
/// <c>POST /v1/rebalance/apply</c> (FS §9, §13, DS §8.6): it reads the index into the shape
/// <see cref="RebalancePlanner"/> works on, and stores what comes back.
///
/// <para>A plan is a PROPOSAL, which is why it is stored at all — an operator looks at the moves before any
/// bytes travel. It is also why it EXPIRES: the free space and the rules it was computed from move on, and an
/// hour-old plan applied blind would be moving blobs by a picture that is no longer true. The job that
/// applies one re-checks every move against the index as it goes, for the same reason.</para></summary>
public sealed class RebalanceService(
    IBlobRepository blobs,
    INodeRepository nodes,
    IPartitionRepository partitions,
    IRuleStore rules,
    IRebalancePlanRepository plans,
    JobService jobs,
    IUnitOfWork uow,
    IClock clock)
{
    /// <summary>FS §9: "Plans expire after 1 h".</summary>
    public static readonly TimeSpan PlanLifetime = TimeSpan.FromHours(1);

    /// <summary>Computes a plan for <paramref name="mode"/> (<c>rules</c> or <c>even</c>).
    /// <paramref name="dryRun"/> true returns it without storing anything — there is nothing to apply and
    /// nothing to expire — so it carries neither an id nor an expiry.</summary>
    public async Task<RebalancePlanView> PlanAsync(string mode, bool dryRun, CancellationToken ct)
    {
        if (mode is not (RebalanceModes.Rules or RebalanceModes.Even))
        {
            throw new ValidationException($"unknown rebalance mode '{mode}' (expected '{RebalanceModes.Rules}' or '{RebalanceModes.Even}').");
        }

        var now = clock.UtcNow;

        // Planning is the only moment anything reads this table, so it is the only moment stale rows can be
        // swept. An expired plan is not a plan any more (FS §9).
        await plans.DeleteExpiredAsync(now, ct).ConfigureAwait(false);

        // EVERY partition, not only the active ones: PlacementEngine already refuses a non-active candidate,
        // and `rules` has to be able to see a partition its rule NAMED even when that partition is read-only,
        // or it would plan a move away from a blob that is already where its rule says it belongs. `Even`
        // applies its own, narrower eligibility (active, with a known capacity).
        var snapshots = (await partitions.GetAllAsync(ct).ConfigureAwait(false))
            .Select(PartitionSnapshot.From)
            .ToList();

        var blobList = await LoadAsync(ct).ConfigureAwait(false);
        var moves = mode == RebalanceModes.Rules
            ? RebalancePlanner.Rules(blobList, snapshots, await rules.GetAsync(ct).ConfigureAwait(false))
            : RebalancePlanner.Even(blobList, snapshots);

        var estimated = moves.Sum(m => m.Size);
        if (dryRun)
        {
            return new RebalancePlanView(null, mode, moves, estimated, null, null);
        }

        var stored = new RebalancePlan
        {
            Id = Id.New(Id.RebalancePlan),
            Mode = mode,
            MovesJson = JsonSerializer.Serialize(moves),
            CreatedAt = now,
            ExpiresAt = now + PlanLifetime,
        };

        await plans.AddAsync(stored, ct).ConfigureAwait(false);
        return new RebalancePlanView(stored.Id, mode, moves, estimated, stored.ExpiresAt, null);
    }

    /// <summary>The stored plan. An expired one is <see cref="NotFoundException"/> whether or not the sweep
    /// has got to the row yet — expiry is a fact about the clock, not about when it was last tidied.</summary>
    public async Task<RebalancePlanView> GetPlanAsync(string planId, CancellationToken ct) =>
        ToView(await RequireAsync(planId, ct).ConfigureAwait(false));

    /// <summary>Turns the plan into the <c>rebalance</c> job that executes it. The job declares both ends of
    /// every move as its partitions, so nothing else touches them while it runs, and no locked prefixes: a
    /// rebalance rewrites no virtual path, and the migrator's compare-and-swap commit is what makes that safe
    /// (DS §8.6). <c>rebalance</c> is a singleton kind, so a second one while this is running is a 409.</summary>
    public async Task<Job> ApplyAsync(string planId, CancellationToken ct)
    {
        var plan = await RequireAsync(planId, ct).ConfigureAwait(false);
        if (plan.AppliedJobId is { } applied)
        {
            throw new ConflictException($"Rebalance plan '{planId}' has already been applied (job {applied}).");
        }

        var moves = MovesOf(plan);
        var partitionIds = moves
            .SelectMany(m => new[] { m.From, m.To })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // ONE transaction, the way PartitionService enqueues a drain. The two writes have to stand or fall
        // together: a job queued without its plan stamped is a rebalance whose plan the next expiry sweep
        // deletes out from under it, and a stamp without a job is a plan nobody can ever apply. A singleton
        // JobConflictException from the enqueue rolls the stamp back with it, so a refusal leaves the plan
        // exactly as the caller found it.
        Job? job = null;
        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                job = await jobs
                    .EnqueueAsync(new EnqueueJob(JobKinds.Rebalance, new RebalanceParams(plan.Id), partitionIds, []), innerCt)
                    .ConfigureAwait(false);

                plan.AppliedJobId = job.Id;
                await plans.UpdateAsync(plan, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return job!;
    }

    private async Task<RebalancePlan> RequireAsync(string planId, CancellationToken ct)
    {
        var plan = await plans.GetByIdAsync(planId, ct).ConfigureAwait(false);
        return plan is null || plan.ExpiresAt <= clock.UtcNow
            ? throw new NotFoundException($"Rebalance plan '{planId}' does not exist or has expired.")
            : plan;
    }

    /// <summary>Every blob in the index with the one thing the planner cannot work out for itself: the live
    /// path of its holder, or null when that holder is trashed. Streamed rather than listed — a rebalance is
    /// planned over the whole index, which is the one table that has no small upper bound.</summary>
    // Known scale limit: one holder lookup per blob (N+1) — fine for the index sizes M8 targets, and the
    // whole plan is held in memory anyway.
    private async Task<IReadOnlyList<RebalanceBlob>> LoadAsync(CancellationToken ct)
    {
        var loaded = new List<RebalanceBlob>();

        await foreach (var blob in blobs.StreamAllAsync(null, ct).ConfigureAwait(false))
        {
            var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false);
            var livePath = holder is { State: NodeState.Live } ? holder.Path : null;
            loaded.Add(new RebalanceBlob(blob.Id, blob.Size, blob.PartitionId, livePath));
        }

        return loaded;
    }

    private static RebalancePlanView ToView(RebalancePlan plan)
    {
        var moves = MovesOf(plan);
        return new RebalancePlanView(plan.Id, plan.Mode, moves, moves.Sum(m => m.Size), plan.ExpiresAt, plan.AppliedJobId);
    }

    private static IReadOnlyList<RebalanceMove> MovesOf(RebalancePlan plan) =>
        JsonSerializer.Deserialize<List<RebalanceMove>>(plan.MovesJson)
        ?? throw new InvalidOperationException($"Rebalance plan '{plan.Id}' has no readable moves.");
}
