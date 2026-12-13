using FluentAssertions;
using Psps.Cli.Commands;

namespace Psps.Server.Tests.Cli;

/// <summary>The <c>sync</c> diff on its own (FS §17) — no server, no filesystem.</summary>
public sealed class SyncPlannerTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_file_the_destination_does_not_have_is_transferred() =>
        SyncPlanner.Decide(Entry("a.txt", 10, Noon), null).Should().Be(SyncDecision.Transfer);

    [Fact]
    public void A_different_size_is_transferred_without_hashing() =>
        SyncPlanner.Decide(Entry("a.txt", 10, Noon), Entry("a.txt", 11, Noon)).Should().Be(SyncDecision.Transfer);

    [Fact]
    public void The_same_size_and_mtime_is_skipped() =>
        SyncPlanner.Decide(Entry("a.txt", 10, Noon), Entry("a.txt", 10, Noon)).Should().Be(SyncDecision.Skip);

    [Fact]
    public void Sub_second_mtime_differences_do_not_count_as_a_change() =>
        SyncPlanner.Decide(Entry("a.txt", 10, Noon.AddMilliseconds(400)), Entry("a.txt", 10, Noon))
            .Should().Be(SyncDecision.Skip);

    [Fact]
    public void The_same_size_with_a_different_mtime_needs_a_hash_comparison() =>
        SyncPlanner.Decide(Entry("a.txt", 10, Noon.AddMinutes(1)), Entry("a.txt", 10, Noon))
            .Should().Be(SyncDecision.CompareHash);

    [Fact]
    public void Items_come_back_in_ordinal_path_order()
    {
        var plan = SyncPlanner.Create(
            [Entry("b.txt", 1, Noon), Entry("a/z.txt", 1, Noon), Entry("a.txt", 1, Noon)],
            [],
            delete: false);

        plan.Items.Select(i => i.Source.RelativePath).Should().Equal("a.txt", "a/z.txt", "b.txt");
        plan.Items.Should().OnlyContain(i => i.Decision == SyncDecision.Transfer);
    }

    [Fact]
    public void Deletions_are_only_produced_when_asked_for()
    {
        var source = new[] { Entry("keep.txt", 1, Noon) };
        var destination = new[] { Entry("keep.txt", 1, Noon), Entry("gone.txt", 1, Noon) };

        SyncPlanner.Create(source, destination, delete: false).Deletions.Should().BeEmpty();

        var withDelete = SyncPlanner.Create(source, destination, delete: true);
        withDelete.Deletions.Select(e => e.RelativePath).Should().Equal("gone.txt");
        withDelete.Items.Should().ContainSingle().Which.Decision.Should().Be(SyncDecision.Skip);
    }

    [Fact]
    public void Each_source_file_is_paired_with_its_destination_counterpart()
    {
        var plan = SyncPlanner.Create(
            [Entry("a.txt", 10, Noon), Entry("b.txt", 10, Noon)],
            [Entry("a.txt", 10, Noon.AddHours(1), "sha-a")],
            delete: false);

        plan.Items[0].Destination!.Sha256.Should().Be("sha-a");
        plan.Items[0].Decision.Should().Be(SyncDecision.CompareHash);
        plan.Items[1].Destination.Should().BeNull();
        plan.Items[1].Decision.Should().Be(SyncDecision.Transfer);
    }

    private static SyncEntry Entry(string path, long size, DateTimeOffset mtime, string? sha256 = null) =>
        new(path, size, mtime, sha256);
}
