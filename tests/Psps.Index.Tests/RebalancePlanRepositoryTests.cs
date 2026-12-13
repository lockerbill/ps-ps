using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;

namespace Psps.Index.Tests;

/// <summary>The M8 <c>rebalance_plans</c> table (DS §3.2): a stored plan is what
/// <c>POST /v1/rebalance/apply</c> reads back an hour later, so every column has to survive the round trip,
/// and expiry has to be a sweep the planner can run without touching plans that are still valid.</summary>
public sealed class RebalancePlanRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 3, 0, 0, TimeSpan.Zero);

    private static RebalancePlan NewPlan(string mode, DateTimeOffset expiresAt) => new()
    {
        Id = Id.New(Id.RebalancePlan),
        Mode = mode,
        MovesJson = """[{"BlobId":"b_1","From":"p_1","To":"p_2","Size":10}]""",
        CreatedAt = Now,
        ExpiresAt = expiresAt,
    };

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_round_trips_every_column()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();

        var plan = NewPlan("even", Now.AddHours(1));
        await plans.AddAsync(plan, ct);

        var stored = await plans.GetByIdAsync(plan.Id, ct);

        stored.Should().NotBeNull();
        stored!.Id.Should().Be(plan.Id);
        stored.Mode.Should().Be("even");
        stored.MovesJson.Should().Be(plan.MovesJson);
        stored.CreatedAt.Should().Be(Now);
        stored.ExpiresAt.Should().Be(Now.AddHours(1));
        stored.AppliedJobId.Should().BeNull();
    }

    [Fact]
    public async Task GetByIdAsync_returns_null_for_an_unknown_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();

        (await plans.GetByIdAsync(Id.New(Id.RebalancePlan), ct)).Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_persists_the_applied_job_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();

        var plan = NewPlan("rules", Now.AddHours(1));
        await plans.AddAsync(plan, ct);

        plan.AppliedJobId = "j_01JAPPLIED";
        await plans.UpdateAsync(plan, ct);

        using var reader = fixture.CreateScope();
        var stored = await reader.ServiceProvider.GetRequiredService<IRebalancePlanRepository>().GetByIdAsync(plan.Id, ct);
        stored!.AppliedJobId.Should().Be("j_01JAPPLIED");
    }

    [Fact]
    public async Task DeleteExpiredAsync_removes_only_the_plans_at_or_past_the_instant_and_returns_the_count()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();

        var expired = NewPlan("even", Now.AddMinutes(-1));
        var exactlyNow = NewPlan("even", Now);
        var alive = NewPlan("even", Now.AddMinutes(1));

        // An applied plan is the running job's record of what it is doing: the job re-reads it on every
        // attempt, and a rebalance resumed after a crash can easily be older than the hour. It is never
        // swept while its job can still read it, however long ago it expired.
        var appliedAndExpired = NewPlan("even", Now.AddHours(-2));
        appliedAndExpired.AppliedJobId = await NewJobAsync(scope, JobStatus.Running, ct);

        await plans.AddAsync(expired, ct);
        await plans.AddAsync(exactlyNow, ct);
        await plans.AddAsync(alive, ct);
        await plans.AddAsync(appliedAndExpired, ct);

        var deleted = await plans.DeleteExpiredAsync(Now, ct);

        deleted.Should().Be(2, "expires_at <= now goes, and the boundary counts as expired");
        (await plans.GetByIdAsync(expired.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(exactlyNow.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(alive.Id, ct)).Should().NotBeNull();
        (await plans.GetByIdAsync(appliedAndExpired.Id, ct)).Should().NotBeNull("an applied plan is kept while its job is still active");
    }

    /// <summary>The other half of the retention rule (DS §8.6). Without it every apply leaves a row behind
    /// for good, because the expiry sweep deliberately never touches an applied plan: the table would grow
    /// one row per rebalance, for ever. Once the job is terminal nothing reads the plan again, so after
    /// <see cref="RebalancePlan.AppliedRetention"/> it goes with the rest.</summary>
    [Fact]
    public async Task DeleteExpiredAsync_sweeps_applied_plans_whose_job_finished_over_the_retention_ago()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();
        var old = Now - RebalancePlan.AppliedRetention - TimeSpan.FromMinutes(1);

        var oldAndFinished = NewPlan("even", old.AddHours(1));
        oldAndFinished.CreatedAt = old;
        oldAndFinished.AppliedJobId = await NewJobAsync(scope, JobStatus.Succeeded, ct);

        var oldAndCancelled = NewPlan("rules", old.AddHours(1));
        oldAndCancelled.CreatedAt = old;
        oldAndCancelled.AppliedJobId = await NewJobAsync(scope, JobStatus.Cancelled, ct);

        // Old enough, but the job is still going: it re-reads the plan on every move.
        var oldAndRunning = NewPlan("even", old.AddHours(1));
        oldAndRunning.CreatedAt = old;
        oldAndRunning.AppliedJobId = await NewJobAsync(scope, JobStatus.Running, ct);

        // Finished, but only just: an operator looking at yesterday's rebalance can still see what it moved.
        var recentAndFinished = NewPlan("even", Now.AddHours(-1));
        recentAndFinished.CreatedAt = Now.AddDays(-1);
        recentAndFinished.AppliedJobId = await NewJobAsync(scope, JobStatus.Failed, ct);

        foreach (var plan in new[] { oldAndFinished, oldAndCancelled, oldAndRunning, recentAndFinished })
        {
            await plans.AddAsync(plan, ct);
        }

        var deleted = await plans.DeleteExpiredAsync(Now, ct);

        deleted.Should().Be(2);
        (await plans.GetByIdAsync(oldAndFinished.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(oldAndCancelled.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(oldAndRunning.Id, ct)).Should().NotBeNull();
        (await plans.GetByIdAsync(recentAndFinished.Id, ct)).Should().NotBeNull();
    }

    private static async Task<string> NewJobAsync(IServiceScope scope, string status, CancellationToken ct)
    {
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = "rebalance",
            Status = status,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = Now.AddDays(-30),
        };

        await jobs.AddAsync(job, ct);
        return job.Id;
    }
}
