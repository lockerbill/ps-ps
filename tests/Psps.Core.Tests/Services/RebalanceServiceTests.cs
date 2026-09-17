using System.Text.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Placement;
using Psps.Core.Services.Rebalance;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The service half of a rebalance (FS §9, DS §8.6): it reads the index, hands the planner a picture
/// of it, and stores the result as a PROPOSAL the operator can look at. A stored plan expires after an
/// hour — the free space and the rules it was computed from move on — and becomes a job exactly once.</summary>
public sealed class RebalanceServiceTests
{
    private const string AProvider = "fake";
    private const string BProvider = "fake-b";
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness()
    {
        var harness = new ServiceTestHarness(new FakeAdapterFactory(AProvider), new FakeAdapterFactory(BProvider));
        harness.EnableDedup();
        return harness;
    }

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>A lopsided pair: A holds eight 1 MiB files of a 16 MiB partition, B is empty.</summary>
    private static async Task<(Partition A, Partition B)> SeedUnevenAsync(ServiceTestHarness harness)
    {
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        for (var i = 0; i < 8; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/f{i}.bin", Payload((int)MiB, i), partitionOverride: "A");
        }

        return (a, b);
    }

    [Fact]
    public async Task A_dry_run_plans_the_moves_and_stores_nothing()
    {
        using var harness = NewHarness();
        var (a, b) = await SeedUnevenAsync(harness);

        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: true, Ct);

        plan.Id.Should().BeNull("a dry run is computed and thrown away");
        plan.ExpiresAt.Should().BeNull();
        plan.Mode.Should().Be(RebalanceModes.Even);
        plan.Moves.Should().NotBeEmpty();
        plan.Moves.Should().OnlyContain(m => m.From == a.Id && m.To == b.Id, "everything is on A and only B has room");
        plan.EstimatedBytes.Should().Be(plan.Moves.Sum(m => m.Size));
        harness.Index.RebalancePlans.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_plan_can_be_read_back_until_it_expires()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);
        var created = harness.Clock.UtcNow;

        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);

        plan.Id.Should().StartWith("rp_");
        plan.ExpiresAt.Should().Be(created.AddHours(1), "FS §9: plans expire after 1 h");
        harness.Index.RebalancePlans.Should().ContainKey(plan.Id!);

        var read = await harness.Rebalance.GetPlanAsync(plan.Id!, Ct);
        read.Should().BeEquivalentTo(plan);

        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        var act = () => harness.Rebalance.GetPlanAsync(plan.Id!, Ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task An_unknown_mode_is_a_validation_error()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);

        var act = () => harness.Rebalance.PlanAsync("bogus", dryRun: true, Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("bogus");
    }

    /// <summary>The expiry sweep runs on the way through: planning is the only moment anything looks at the
    /// table, so it is the only moment stale rows can be dropped.</summary>
    [Fact]
    public async Task Planning_drops_plans_that_have_expired()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);

        var stale = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);

        harness.Index.RebalancePlans.Should().NotContainKey(stale.Id!);
    }

    /// <summary>The other half of the sweep. An applied plan survives its expiry because the job is still
    /// reading it, which on its own would leave one row per rebalance in the table for ever; once the job is
    /// terminal and the plan is older than <see cref="RebalancePlan.AppliedRetention"/>, the next planning
    /// pass takes it.</summary>
    [Fact]
    public async Task Planning_drops_applied_plans_whose_job_finished_over_the_retention_ago()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);
        var applied = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);
        var job = await harness.Rebalance.ApplyAsync(applied.Id!, Ct);

        // Past the retention, but the job is still queued: the plan is what it will read when it runs.
        harness.Clock.Advance(RebalancePlan.AppliedRetention + TimeSpan.FromMinutes(1));
        await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: true, Ct);
        harness.Index.RebalancePlans.Should().ContainKey(applied.Id!);

        await harness.RunJobToCompletionAsync(job.Id, Ct);
        await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: true, Ct);

        harness.Index.RebalancePlans.Should().NotContainKey(applied.Id!);
    }

    [Fact]
    public async Task Applying_a_plan_enqueues_one_rebalance_job_over_the_partitions_it_touches()
    {
        using var harness = NewHarness();
        var (a, b) = await SeedUnevenAsync(harness);
        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);

        var job = await harness.Rebalance.ApplyAsync(plan.Id!, Ct);

        job.Kind.Should().Be(JobKinds.Rebalance);
        job.Status.Should().Be(JobStatus.Queued);
        JsonSerializer.Deserialize<RebalanceParams>(job.ParamsJson)!.PlanId.Should().Be(plan.Id);
        JsonSerializer.Deserialize<List<string>>(job.PartitionIdsJson)
            .Should().BeEquivalentTo([a.Id, b.Id], "the job performs I/O against both ends of every move");

        (await harness.Rebalance.GetPlanAsync(plan.Id!, Ct)).AppliedJobId.Should().Be(job.Id);

        var again = () => harness.Rebalance.ApplyAsync(plan.Id!, Ct);
        await again.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task An_expired_plan_cannot_be_applied()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);
        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);

        harness.Clock.Advance(TimeSpan.FromMinutes(61));

        var act = () => harness.Rebalance.ApplyAsync(plan.Id!, Ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task An_unknown_plan_is_not_found()
    {
        using var harness = NewHarness();

        var act = () => harness.Rebalance.GetPlanAsync("rp_nope", Ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The <c>rules</c> mode over the real index: the blob's live path comes from its holder node,
    /// and only the file the rule matches is planned to move.</summary>
    [Fact]
    public async Task Rules_mode_plans_the_blobs_whose_rule_names_another_partition()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        var photo = await TestSupport.UploadAsync(harness, "/vol/photos/p.bin", Payload(2048, 1), partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/docs/d.bin", Payload(1024, 2), partitionOverride: "A");

        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "photos to B",
                    Enabled: true,
                    new RuleMatch(null, "/vol/photos/**", null, null, null),
                    [new RuleTarget("B", null)],
                    RuleFallback.Fail),
            ],
            Ct);

        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Rules, dryRun: true, Ct);

        plan.Moves.Should().ContainSingle()
            .Which.BlobId.Should().Be(photo.Node.Blob!.Id);
    }

    /// <summary>The service hands the planner EVERY partition, not only the active ones: the blob sits on a
    /// read-only partition its rule still names, so it must stay. A service that filtered the snapshots down
    /// to the active partitions would hide that target from <c>ExplicitTargets</c> and plan a pointless
    /// move.</summary>
    [Fact]
    public async Task Rules_mode_sees_a_read_only_partition_a_rule_names()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/photos/p.bin", Payload(2048, 4), partitionOverride: "A");
        harness.Index.Partitions[a.Id].State = PartitionState.ReadOnly;

        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "photos on A or B",
                    Enabled: true,
                    new RuleMatch(null, "/vol/photos/**", null, null, null),
                    [new RuleTarget("A", null), new RuleTarget("B", null)],
                    RuleFallback.MostFree),
            ],
            Ct);

        (await harness.Rebalance.PlanAsync(RebalanceModes.Rules, dryRun: true, Ct)).Moves
            .Should().BeEmpty("the blob is already on an explicit target of its rule");
    }

    /// <summary>The enqueue and the stamp are one transaction. A rebalance that is already queued makes the
    /// enqueue a <see cref="JobConflictException"/>, and the plan must come out of it exactly as it went in:
    /// a plan stamped with a job that does not exist could never be applied, and a job without a stamped plan
    /// is a rebalance whose plan the next expiry sweep would delete under it.</summary>
    [Fact]
    public async Task A_refused_enqueue_leaves_the_plan_unapplied()
    {
        using var harness = NewHarness();
        await SeedUnevenAsync(harness);
        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Rebalance, new RebalanceParams("rp_somebody_elses"), [], []), Ct);

        var act = () => harness.Rebalance.ApplyAsync(plan.Id!, Ct);

        await act.Should().ThrowAsync<JobConflictException>();
        harness.Index.RebalancePlans[plan.Id!].AppliedJobId.Should().BeNull();
    }

    /// <summary>A trashed holder has no live path, so <c>rules</c> leaves it alone — the service is what
    /// reads that fact off the node row.</summary>
    [Fact]
    public async Task Rules_mode_leaves_a_trashed_holder_where_it_is()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/photos/gone.bin", Payload(2048, 3), partitionOverride: "A");
        await harness.Namespace.DeleteAsync(Psps.Core.Paths.VirtualPath.Parse("/vol/photos/gone.bin"), false, false, Ct);

        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "photos to B",
                    Enabled: true,
                    new RuleMatch(null, "/vol/photos/**", null, null, null),
                    [new RuleTarget("B", null)],
                    RuleFallback.Fail),
            ],
            Ct);

        (await harness.Rebalance.PlanAsync(RebalanceModes.Rules, dryRun: true, Ct)).Moves.Should().BeEmpty();
    }
}
