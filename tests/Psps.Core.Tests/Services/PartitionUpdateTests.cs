using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Options;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary><see cref="PartitionService.UpdateAsync"/> and <see cref="HealthService"/> (task-5-brief.md;
/// FS §4.1–4.3): the invariants the HTTP tests cannot see from outside — that a patch never disturbs the live
/// counters, and that a failed provider check is recorded rather than thrown.</summary>
public sealed class PartitionUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UpdateAsync_never_writes_the_live_counters()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", usedBytes: 900, capacityBytes: 10_000);

        // The caller's copy is stale, exactly as a detached read would be after a concurrent upload.
        var stale = (await harness.Partitions.GetAsync("p1", Ct));
        stale.UsedBytes = 0;

        await harness.Partitions.UpdateAsync("p1", new PartitionPatch(Priority: 5), Ct);

        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(900);
        harness.Index.Partitions[partition.Id].Priority.Should().Be(5);
    }

    [Fact]
    public async Task Setting_a_state_by_hand_forgets_the_remembered_previous_state()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", state: PartitionState.Unreachable);
        partition.PreviousState = "active";

        var updated = (await harness.Partitions.UpdateAsync("p1", new PartitionPatch(State: PartitionState.Disabled), Ct)).Partition;

        updated.State.Should().Be(PartitionState.Disabled);
        updated.PreviousState.Should().BeNull();
    }

    [Fact]
    public async Task Setting_a_state_by_hand_resets_the_health_check_failure_counter()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", state: PartitionState.Active);
        harness.HealthState.RecordFailure(partition.Id);
        harness.HealthState.RecordFailure(partition.Id);

        await harness.Partitions.UpdateAsync("p1", new PartitionPatch(State: PartitionState.ReadOnly), Ct);

        // If the two failures above had survived the PATCH, this third RecordFailure would return 3; a reset
        // counter starts back at 1.
        harness.HealthState.RecordFailure(partition.Id).Should().Be(1, "a manual state change must reset the breaker's memory of past failures");
    }

    [Fact]
    public async Task Removing_a_partition_resets_its_health_check_failure_counter()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.HealthState.RecordFailure(partition.Id);
        harness.HealthState.RecordFailure(partition.Id);

        await harness.Partitions.RemoveAsync("p1", force: false, Ct);

        harness.HealthState.RecordFailure(partition.Id).Should().Be(1, "removing the partition must reset the breaker's memory of past failures");
    }

    [Fact]
    public async Task UpdateAsync_moves_updated_at_so_the_adapter_registry_rebuilds()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var before = partition.UpdatedAt;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));

        var updated = (await harness.Partitions.UpdateAsync("p1", new PartitionPatch(Priority: 1), Ct)).Partition;

        updated.UpdatedAt.Should().BeAfter(before);
    }

    [Fact]
    public async Task UpdateAsync_of_an_unknown_partition_throws_not_found()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Partitions.UpdateAsync("nope", new PartitionPatch(Priority: 1), Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task Renaming_a_partition_to_its_own_name_is_allowed()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var updated = (await harness.Partitions.UpdateAsync("p1", new PartitionPatch(Name: "p1"), Ct)).Partition;

        updated.Name.Should().Be("p1");
    }

    [Theory]
    [InlineData("Fast")]
    [InlineData("-leading")]
    [InlineData("has space")]
    [InlineData("")]
    public async Task An_invalid_tag_is_rejected(string tag)
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var act = () => harness.Partitions.UpdateAsync("p1", new PartitionPatch(Tags: [tag]), Ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task A_new_partition_takes_its_headroom_from_the_placement_defaults()
    {
        var harness = new ServiceTestHarness();
        harness.Settings.Current = new PspsOptions();
        harness.Settings.Current.Placement.DefaultHeadroomBytes = 4096;
        harness.Settings.Current.Placement.DefaultHeadroomPercent = 3;

        var partition = await harness.Partitions.AddAsync(
            new PartitionCreate("p1", "fake", null, new System.Text.Json.Nodes.JsonObject { ["path"] = "/mnt/x" }, null, null),
            Ct);

        partition.HeadroomBytes.Should().Be(4096);
        partition.HeadroomPercent.Should().Be(3);
    }

    [Fact]
    public async Task Health_probe_records_success_and_refreshes_the_provider_figures()
    {
        var adapter = new InMemoryAdapter { CapacityBytes = 8000 };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter, capacityBytes: 1, capacityOverrideBytes: 4242);

        var checked1 = await harness.Health.CheckAsync("p1", Ct);

        checked1.HealthOk.Should().BeTrue();
        checked1.HealthCheckedAt.Should().NotBeNull();
        checked1.CapacityBytes.Should().Be(8000, "a successful check refreshes what the provider reports");
        checked1.CapacityOverrideBytes.Should().Be(4242, "but never the user's override");
        harness.Index.Partitions[partition.Id].HealthOk.Should().BeTrue();
    }

    [Fact]
    public async Task A_patch_never_undoes_the_health_and_capacity_columns_the_health_path_owns()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter, capacityBytes: 1000);
        var checkedAt = harness.Clock.UtcNow;

        // The upload path records a quota failure on the partition...
        await ((IPartitionRepository)harness.Index).RecordHealthAsync(
            partition.Id, ok: false, "account is full", checkedAt, shrinkCapacityToUsed: true, authFailure: true, Ct);

        // ...and a PATCH arrives afterwards, carrying a copy of the row read before any of that.
        var patched = (await harness.Partitions.UpdateAsync("p1", new PartitionPatch(Priority: 7, Tags: ["archive"]), Ct)).Partition;

        patched.Priority.Should().Be(7, "the columns a user's edit owns are still written");
        patched.Tags.Should().ContainSingle().Which.Should().Be("archive");

        var stored = harness.Index.Partitions[partition.Id];
        stored.HealthOk.Should().BeFalse("a PATCH must never mark an unhealthy partition healthy again");
        stored.HealthError.Should().Be("account is full");
        stored.HealthCheckedAt.Should().Be(checkedAt);
        stored.AuthFailure.Should().BeTrue();
        stored.CapacityShrunkBytes.Should().Be(0, "nor lift a capacity shrink");
        stored.CapacityBytes.Should().Be(1000);
    }

    [Fact]
    public async Task Health_probe_records_a_failure_instead_of_throwing()
    {
        var adapter = new InMemoryAdapter { HealthOk = false, HealthError = "account is gone", CapacityBytes = 8000 };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, capacityBytes: 1000);

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.HealthOk.Should().BeFalse();
        result.HealthError.Should().Be("account is gone");
        result.CapacityBytes.Should().Be(1000, "a failed check says nothing trustworthy about capacity");
    }

    [Fact]
    public async Task Health_probe_of_an_unknown_partition_throws_not_found()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Health.CheckAsync("nope", Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
