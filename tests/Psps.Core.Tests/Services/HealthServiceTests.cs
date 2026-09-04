using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>task-6-brief.md / contracts.md "Health checks" (FS §4.3, DS §5.3): the consecutive-failure
/// breaker, auto-recovery via <see cref="Partition.PreviousState"/>, immediate <c>StorageAuthException</c>
/// handling, quota refresh, the sweep's Disabled skip, and the 30 s (here, test-configured) timeout.</summary>
public sealed class HealthServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Three_consecutive_failures_trip_the_breaker_and_save_the_previous_state()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter, state: PartitionState.Active);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "down") : null;

        await harness.Health.CheckAsync("p1", Ct);
        harness.Index.Partitions[partition.Id].State.Should().Be(PartitionState.Active, "one failure is not enough to trip the breaker");

        await harness.Health.CheckAsync("p1", Ct);
        harness.Index.Partitions[partition.Id].State.Should().Be(PartitionState.Active, "two failures are still not enough");

        var afterThird = await harness.Health.CheckAsync("p1", Ct);

        afterThird.State.Should().Be(PartitionState.Unreachable);
        afterThird.PreviousState.Should().Be("active");
        afterThird.HealthOk.Should().BeFalse();
        afterThird.HealthError.Should().Be("down");
    }

    [Fact]
    public async Task A_successful_check_restores_the_previous_state_and_resets_the_counter()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, state: PartitionState.ReadOnly);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "down") : null;

        await harness.Health.CheckAsync("p1", Ct);
        await harness.Health.CheckAsync("p1", Ct);
        var tripped = await harness.Health.CheckAsync("p1", Ct);
        tripped.State.Should().Be(PartitionState.Unreachable);
        tripped.PreviousState.Should().Be("readonly");

        adapter.ThrowOn = null;
        var recovered = await harness.Health.CheckAsync("p1", Ct);

        recovered.State.Should().Be(PartitionState.ReadOnly, "the state from before the breaker tripped");
        recovered.PreviousState.Should().BeNull();
        recovered.HealthOk.Should().BeTrue();

        // The counter reset by the recovery above: two more failures must not trip the breaker again — it
        // takes three fresh ones.
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "down again") : null;
        await harness.Health.CheckAsync("p1", Ct);
        var afterTwoMore = await harness.Health.CheckAsync("p1", Ct);

        afterTwoMore.State.Should().Be(PartitionState.ReadOnly, "the failure counter was reset by the recovery, so two more failures is not three");
    }

    [Fact]
    public async Task A_storage_auth_exception_trips_the_breaker_immediately()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, state: PartitionState.Active);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageAuthException("fake", "bad credentials") : null;

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.State.Should().Be(PartitionState.Unreachable);
        result.PreviousState.Should().Be("active");
        result.HealthOk.Should().BeFalse();
        result.AuthFailure.Should().BeTrue();
    }

    [Fact]
    public async Task A_successful_check_refreshes_capacity_and_provider_used_bytes_but_never_the_override()
    {
        var adapter = new InMemoryAdapter { CapacityBytes = 8000 };
        await adapter.PutAsync(ProviderPath.Parse("existing"), new MemoryStream(new byte[500]), 500, new PutOptions(), Ct);
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, capacityBytes: 1, capacityOverrideBytes: 4242);

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.CapacityBytes.Should().Be(8000, "the provider's reported capacity is authoritative");
        result.ProviderUsedBytes.Should().Be(500);
        result.CapacityOverrideBytes.Should().Be(4242, "the user's override is never touched by a health check");
    }

    [Fact]
    public async Task A_successful_check_clears_a_capacity_shrink_left_by_a_failed_upload()
    {
        var adapter = new InMemoryAdapter { CapacityBytes = 8000 };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        // What RecordHealthAsync(shrinkCapacityToUsed: true) leaves behind after a provider quota error.
        var partition = harness.AddPartition("p1", adapter, capacityBytes: 8000, capacityShrunkBytes: 500, usedBytes: 500);
        partition.EffectiveCapacityBytes().Should().Be(500, "the shrink caps the effective capacity while it stands");

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.HealthOk.Should().BeTrue();
        result.CapacityShrunkBytes.Should().BeNull("the shrink holds only until the next SUCCESSFUL check (FS §5.4 step 6)");
        result.EffectiveCapacityBytes().Should().Be(8000);
    }

    [Fact]
    public async Task A_failed_check_leaves_a_capacity_shrink_standing()
    {
        var adapter = new InMemoryAdapter { CapacityBytes = 8000 };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, capacityBytes: 8000, capacityShrunkBytes: 500, usedBytes: 500);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "down") : null;

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.HealthOk.Should().BeFalse();
        result.CapacityShrunkBytes.Should().Be(500, "only a check that actually reached the provider can lift it");
    }

    [Fact]
    public async Task Disabled_partitions_are_skipped_by_the_sweep()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, state: PartitionState.Disabled);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "should never be seen") : null;

        await harness.Health.CheckAllAsync(Ct);

        adapter.Calls.Should().NotContain("health", "a Disabled partition must not be probed by the sweep");
    }

    [Fact]
    public async Task Disabled_partitions_are_skipped_by_the_on_demand_check_too()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter, state: PartitionState.Disabled);
        adapter.ThrowOn = (op, _) => op == "health" ? new StorageUnavailableException("fake", "should never be seen") : null;

        var result = await harness.Health.CheckAsync("p1", Ct);

        result.State.Should().Be(PartitionState.Disabled);
        result.HealthOk.Should().BeTrue("an on-demand check on a Disabled partition must leave it exactly as it was");
        adapter.Calls.Should().NotContain("health", "a Disabled partition must not be probed by POST /health either");
        harness.HealthState.RecordFailure(partition.Id).Should().Be(1, "the skip must never have touched the failure counter");
    }

    [Fact]
    public async Task A_check_that_times_out_is_recorded_as_a_failure()
    {
        var adapter = new InMemoryAdapter { HealthDelay = TimeSpan.FromSeconds(5) };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        harness.AddPartition("p1", adapter, state: PartitionState.Active);
        var health = new HealthService(harness.Index, harness.Registry, harness.Clock, harness.HealthState, NullLogger<HealthService>.Instance, TimeSpan.FromMilliseconds(50));

        var result = await health.CheckAsync("p1", Ct);

        result.HealthOk.Should().BeFalse();
        result.State.Should().Be(PartitionState.Active, "one timeout alone is not three failures");
    }

    [Fact]
    public async Task A_check_never_touches_used_or_reserved_bytes()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter, usedBytes: 900, reservedBytes: 100, capacityBytes: 10_000);

        await harness.Health.CheckAsync("p1", Ct);

        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(900);
        harness.Index.Partitions[partition.Id].ReservedBytes.Should().Be(100);
    }

    [Fact]
    public async Task CheckAsync_of_an_unknown_partition_throws_not_found()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Health.CheckAsync("nope", Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
