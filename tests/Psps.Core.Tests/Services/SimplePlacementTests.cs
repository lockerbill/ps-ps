using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Tests.Services;

public sealed class SimplePlacementTests
{
    [Fact]
    public async Task ChooseAsync_without_override_picks_the_active_partition_with_the_most_free_space()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("small", capacityBytes: 1000, usedBytes: 900);
        var roomy = harness.AddPartition("roomy", capacityBytes: 1000, usedBytes: 100);

        var chosen = await harness.Placement.ChooseAsync(10, null, TestContext.Current.CancellationToken);

        // Candidates in preference order (DS §6.1 step 3): most free space first, so UploadService's
        // prepare loop tries `roomy` before falling through to anything else.
        chosen[0].Id.Should().Be(roomy.Id);
        chosen.Should().HaveCount(2);
    }

    [Fact]
    public async Task ChooseAsync_skips_non_active_partitions()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("draining", state: PartitionState.Draining, capacityBytes: 1000);
        var active = harness.AddPartition("active", capacityBytes: 1000);

        var chosen = await harness.Placement.ChooseAsync(10, null, TestContext.Current.CancellationToken);

        chosen.Should().ContainSingle().Which.Id.Should().Be(active.Id);
    }

    [Fact]
    public async Task ChooseAsync_throws_InsufficientStorage_with_no_partitions_at_all()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Placement.ChooseAsync(10, null, TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Message.Should().Be("no active partitions");
    }

    [Fact]
    public async Task ChooseAsync_throws_InsufficientStorage_listing_every_rejected_partition()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("ro", state: PartitionState.ReadOnly, capacityBytes: 1000);
        harness.AddPartition("full", capacityBytes: 100, usedBytes: 100);

        var act = () => harness.Placement.ChooseAsync(10, null, TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        var rejected = (System.Collections.IEnumerable)exception.Which.Details!["rejected"]!;
        rejected.Cast<object>().Should().HaveCount(2);
    }

    [Fact]
    public async Task ChooseAsync_with_override_returns_that_partition()
    {
        var harness = new ServiceTestHarness();
        var target = harness.AddPartition("target", capacityBytes: 1000);
        harness.AddPartition("other", capacityBytes: 1000);

        var chosen = await harness.Placement.ChooseAsync(10, "target", TestContext.Current.CancellationToken);

        // An override is a single candidate: no falling back to "other".
        chosen.Should().ContainSingle().Which.Id.Should().Be(target.Id);
    }

    [Fact]
    public async Task ChooseAsync_with_override_to_a_missing_partition_throws_NotFound()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Placement.ChooseAsync(10, "missing", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task ChooseAsync_with_override_to_a_readonly_partition_throws_PartitionReadOnly()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("ro", state: PartitionState.ReadOnly);

        var act = () => harness.Placement.ChooseAsync(10, "ro", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionReadOnlyException>();
    }

    [Fact]
    public async Task ChooseAsync_with_override_to_a_disabled_partition_throws_PartitionUnavailable()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("disabled", state: PartitionState.Disabled);

        var act = () => harness.Placement.ChooseAsync(10, "disabled", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
    }

    [Fact]
    public async Task ChooseAsync_with_override_too_small_throws_InsufficientStorage()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("small", capacityBytes: 100, headroomBytes: 0);

        var act = () => harness.Placement.ChooseAsync(1000, "small", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InsufficientStorageException>();
    }

    [Fact]
    public async Task ChooseAsync_applies_headroom_as_the_max_of_bytes_and_percent()
    {
        var harness = new ServiceTestHarness();
        // capacity 1000, headroomPercent 10% -> 100 bytes headroom (beats the 10-byte HeadroomBytes floor).
        harness.AddPartition("p", capacityBytes: 1000, usedBytes: 0, headroomBytes: 10, headroomPercent: 10);

        // free = 1000 - 0 - 0 - 100 = 900; asking for 901 must fail, 900 must succeed.
        var failing = () => harness.Placement.ChooseAsync(901, "p", TestContext.Current.CancellationToken);
        await failing.Should().ThrowAsync<InsufficientStorageException>();

        var chosen = await harness.Placement.ChooseAsync(900, "p", TestContext.Current.CancellationToken);
        chosen.Should().ContainSingle().Which.Name.Should().Be("p");
    }
}
