using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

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
        // swept, however long ago it expired.
        var appliedAndExpired = NewPlan("even", Now.AddHours(-2));
        appliedAndExpired.AppliedJobId = "j_01JRUNNING";

        await plans.AddAsync(expired, ct);
        await plans.AddAsync(exactlyNow, ct);
        await plans.AddAsync(alive, ct);
        await plans.AddAsync(appliedAndExpired, ct);

        var deleted = await plans.DeleteExpiredAsync(Now, ct);

        deleted.Should().Be(2, "expires_at <= now goes, and the boundary counts as expired");
        (await plans.GetByIdAsync(expired.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(exactlyNow.Id, ct)).Should().BeNull();
        (await plans.GetByIdAsync(alive.Id, ct)).Should().NotBeNull();
        (await plans.GetByIdAsync(appliedAndExpired.Id, ct)).Should().NotBeNull("an applied plan is kept as the job's record");
    }
}
