using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Placement;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

public sealed class PlacementServiceTests
{
    private static readonly VirtualPath Path = VirtualPath.Parse("/vol/file.bin");

    [Fact]
    public async Task ChooseAsync_returns_the_active_partitions_most_free_first()
    {
        var harness = new ServiceTestHarness();
        var roomy = harness.AddPartition("roomy", capacityBytes: 1000, usedBytes: 100);
        var tight = harness.AddPartition("tight", capacityBytes: 1000, usedBytes: 800);

        var decision = await harness.Placement.ChooseAsync(Path, 50, null, null, TestContext.Current.CancellationToken);

        decision.Candidates.Select(p => p.Id).Should().Equal(roomy.Id, tight.Id);
        decision.Result.MatchedRule.Should().BeNull("no rules are configured, so the built-in default applies");
    }

    [Fact]
    public async Task ChooseAsync_skips_the_excluded_partition()
    {
        var harness = new ServiceTestHarness();
        var roomy = harness.AddPartition("roomy", capacityBytes: 1000, usedBytes: 100);
        var tight = harness.AddPartition("tight", capacityBytes: 1000, usedBytes: 800);

        var decision = await harness.Placement.ChooseAsync(Path, 50, null, roomy.Id, TestContext.Current.CancellationToken);

        decision.Candidates.Select(p => p.Id).Should().Equal(tight.Id);
        decision.Result.Rejected.Should().ContainSingle().Which.Reason.Should().Be("excluded");
    }

    [Fact]
    public async Task ChooseAsync_follows_the_first_matching_rule()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("roomy", capacityBytes: 1000, usedBytes: 100);
        var archive = harness.AddPartition("archive", capacityBytes: 1000, usedBytes: 900);
        var ct = TestContext.Current.CancellationToken;

        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "bins to archive",
                    Enabled: true,
                    new RuleMatch(null, null, ["bin"], null, null),
                    [new RuleTarget("archive", null)],
                    RuleFallback.Fail),
            ],
            ct);

        var decision = await harness.Placement.ChooseAsync(Path, 50, null, null, ct);

        decision.Result.MatchedRule!.Name.Should().Be("bins to archive");
        decision.Candidates.Select(p => p.Id)
            .Should().ContainSingle("fallback 'fail' means the rule's targets are the whole candidate list")
            .Which.Should().Be(archive.Id);
    }

    [Fact]
    public async Task ChooseAsync_with_an_unknown_override_throws_NotFound()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1", capacityBytes: 1000);

        var act = () => harness.Placement.ChooseAsync(Path, 50, "nope", null, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<NotFoundException>()).Which.Message.Should().Contain("nope");
    }

    [Fact]
    public async Task ChooseAsync_with_an_override_onto_a_readonly_partition_throws_PartitionReadOnly()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("ro", state: PartitionState.ReadOnly, capacityBytes: 1000);

        var act = () => harness.Placement.ChooseAsync(Path, 50, "ro", null, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<PartitionReadOnlyException>()).Which.Message.Should().Contain("read-only");
    }

    [Theory]
    [InlineData(PartitionState.Disabled, "disabled")]
    [InlineData(PartitionState.Unreachable, "unreachable")]
    [InlineData(PartitionState.Draining, "draining")]
    public async Task ChooseAsync_with_an_override_onto_any_other_dead_state_throws_PartitionUnavailable(PartitionState state, string text)
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("dead", state: state, capacityBytes: 1000);

        var act = () => harness.Placement.ChooseAsync(Path, 50, "dead", null, TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<PartitionUnavailableException>();
        exception.Which.PartitionName.Should().Be("dead");
        exception.Which.Message.Should().Contain(text);
    }

    [Fact]
    public async Task ChooseAsync_with_an_override_onto_a_full_partition_throws_InsufficientStorage()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("small", capacityBytes: 1024, usedBytes: 1024);

        var act = () => harness.Placement.ChooseAsync(Path, 2048, "small", null, TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Message.Should().Be("No partition can accept 2.0 KiB");
        Reasons(exception.Which).Should().ContainSingle().Which.Should().Be(("small", "free 0 B < 2.0 KiB"));
    }

    [Fact]
    public async Task ChooseAsync_without_any_partitions_throws_InsufficientStorage_with_an_empty_rejected_list()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Placement.ChooseAsync(Path, 50, null, null, TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Message.Should().Be("no active partitions");
        Reasons(exception.Which).Should().BeEmpty();
    }

    [Fact]
    public async Task ChooseAsync_lists_every_partition_and_its_reason_when_none_can_take_the_blob()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("full", capacityBytes: 1024, usedBytes: 1024);
        harness.AddPartition("off", state: PartitionState.Disabled, capacityBytes: 1_000_000);
        var ct = TestContext.Current.CancellationToken;

        // Both are named targets, so both are judged (and rejected) rather than the disabled one simply never
        // being offered — the default candidate list only ever contains active partitions.
        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "everything",
                    Enabled: true,
                    new RuleMatch(null, null, null, null, null),
                    [new RuleTarget("full", null), new RuleTarget("off", null)],
                    RuleFallback.Fail),
            ],
            ct);

        var act = () => harness.Placement.ChooseAsync(Path, 2048, null, null, ct);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Message.Should().Be("No partition can accept 2.0 KiB");
        Reasons(exception.Which).Should().BeEquivalentTo(
        [
            ("full", "free 0 B < 2.0 KiB"),
            ("off", "state disabled"),
        ]);
    }

    /// <summary>The FS §15 <c>details.rejected</c> payload, flattened to (partition, reason) pairs.</summary>
    private static List<(string Partition, string Reason)> Reasons(InsufficientStorageException exception) =>
    [
        .. ((IEnumerable<object?>)exception.Details!["rejected"]!)
            .Cast<Dictionary<string, object?>>()
            .Select(r => ((string)r["partition"]!, (string)r["reason"]!)),
    ];
}
