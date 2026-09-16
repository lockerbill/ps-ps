using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Placement;
using Psps.Core.Services.Rebalance;

namespace Psps.Core.Tests.Services;

/// <summary>The pure half of a rebalance (FS §9, DS §8.6). Nothing here touches the index or a provider: a
/// plan is a function of the blobs, the partitions and the rules, which is what makes both modes testable as
/// a table.
///
/// <para><c>rules</c> moves a blob only TOWARD a rule's explicit targets — fallback ordering, which is what
/// places a new upload when no target has room, never moves anything that already exists. <c>even</c>
/// equalises fill percentage and must leave a partition whose capacity nobody knows alone.</para></summary>
public sealed class RebalancePlannerTests
{
    private static readonly RuleMatch AnyPath = new(null, null, null, null, null);

    private static PartitionSnapshot P(
        string id,
        PartitionState state = PartitionState.Active,
        long? capacity = 1000,
        long used = 0,
        long reserved = 0,
        long headroomBytes = 0,
        double headroomPercent = 0) =>
        new(id, id, state, [], 0, capacity, used, reserved, headroomBytes, headroomPercent);

    private static PlacementRule Rule(
        IReadOnlyList<RuleTarget> targets,
        string? glob = "/photos/**",
        RuleFallback fallback = RuleFallback.MostFree) =>
        new("r_1", 0, "photos", true, AnyPath with { PathGlob = glob }, targets, fallback);

    private static RebalanceBlob Blob(string id, string partitionId, long size = 100, string? livePath = "/photos/x.bin") =>
        new(id, size, partitionId, livePath);

    // ---------------------------------------------------------------- rules

    [Fact]
    public void Rules_moves_a_blob_to_the_partition_its_rule_names()
    {
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A")],
            [P("A", used: 100), P("B")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().Equal(new RebalanceMove("b_1", "A", "B", 100));
    }

    [Fact]
    public void Rules_leaves_a_blob_that_is_already_on_an_explicit_target()
    {
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A")],
            [P("A", used: 100), P("B")],
            [Rule([new RuleTarget("A", null), new RuleTarget("B", null)])]);

        moves.Should().BeEmpty("the blob is already on one of the rule's targets, whichever is listed first");
    }

    [Fact]
    public void Rules_never_moves_on_the_strength_of_the_fallback_ordering()
    {
        // B is the rule's only target and has no room, so placement would fall back to C for a new upload.
        // Existing content must not follow that fallback: only an explicit target moves a blob.
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A", size: 900)],
            [P("A", used: 900), P("B", used: 990), P("C")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().BeEmpty();
    }

    [Fact]
    public void Rules_leaves_a_blob_no_rule_matches()
    {
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A", livePath: "/docs/x.bin")],
            [P("A", used: 100), P("B")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().BeEmpty();
    }

    [Fact]
    public void Rules_never_moves_a_trashed_holder()
    {
        // A trashed holder has no live path to evaluate a rule against, and FS §9 places one by its
        // originalPath only when a DRAIN has to move it somewhere. A rules rebalance leaves it alone.
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A", livePath: null)],
            [P("A", used: 100), P("B")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().BeEmpty();
    }

    [Fact]
    public void Rules_stops_when_the_target_has_room_for_no_more()
    {
        // B fits exactly one of the two 600-byte blobs; the planner tracks what it has already promised,
        // so the second blob is left where it is instead of being planned into a partition that is full.
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A", size: 600, livePath: "/photos/1.bin"), Blob("b_2", "A", size: 600, livePath: "/photos/2.bin")],
            [P("A", used: 1200, capacity: 2000), P("B")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().Equal(new RebalanceMove("b_1", "A", "B", 600));
    }

    /// <summary>A rule's explicit targets are read as NAMED, whatever state those partitions are in: the blob
    /// is already on one of them, so it stays, even though that partition is read-only and could not receive a
    /// new upload.</summary>
    [Fact]
    public void Rules_leaves_a_blob_on_a_read_only_partition_its_rule_still_names()
    {
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A")],
            [P("A", state: PartitionState.ReadOnly, used: 100), P("B")],
            [Rule([new RuleTarget("A", null), new RuleTarget("B", null)])]);

        moves.Should().BeEmpty();
    }

    /// <summary>The other half of the same rule: a target that cannot be written to never receives a move, and
    /// the active partition the fallback would offer is not a target, so nothing happens at all.</summary>
    [Fact]
    public void Rules_never_moves_onto_a_read_only_target()
    {
        var moves = RebalancePlanner.Rules(
            [Blob("b_1", "A")],
            [P("A", used: 100), P("B", state: PartitionState.ReadOnly), P("C")],
            [Rule([new RuleTarget("B", null)])]);

        moves.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- even

    /// <summary>Nine, one and five blobs of 100 on three partitions of 1000: 90 %, 10 %, 50 %, mean 50 %.
    /// Every move must strictly reduce the spread, and the plan must land inside the tolerance.</summary>
    [Fact]
    public void Even_equalises_fill_and_every_move_strictly_reduces_the_spread()
    {
        var partitions = new[] { P("A", used: 900), P("B", used: 100), P("C", used: 500) };
        var blobs = Table(("A", 9), ("B", 1), ("C", 5));

        var moves = RebalancePlanner.Even(blobs, partitions);

        moves.Should().NotBeEmpty();
        AssertSpreadStrictlyDecreases(partitions, moves);
        Spread(Simulate(partitions, moves)).Should().BeLessThanOrEqualTo(0.02, "the tolerance is what the plan promises");
    }

    [Fact]
    public void Even_leaves_a_partition_whose_capacity_is_unknown_alone()
    {
        var partitions = new[] { P("A", capacity: null, used: 900), P("B", used: 900), P("C", used: 100) };
        var blobs = Table(("A", 9), ("B", 9), ("C", 1));

        var moves = RebalancePlanner.Even(blobs, partitions);

        moves.Should().NotBeEmpty("B and C are still uneven");
        moves.Should().OnlyContain(m => m.From != "A" && m.To != "A", "a partition with no known capacity has no fill percentage");
    }

    [Fact]
    public void Even_respects_headroom_on_the_destination()
    {
        // B is empty but reserves 950 of its 1000 bytes as headroom, so not one 100-byte blob fits.
        var partitions = new[] { P("A", used: 900), P("B", headroomBytes: 950) };
        var blobs = Table(("A", 9));

        RebalancePlanner.Even(blobs, partitions).Should().BeEmpty();
    }

    [Fact]
    public void Even_is_deterministic()
    {
        var partitions = new[] { P("A", used: 900), P("B", used: 100), P("C", used: 500) };
        var blobs = Table(("A", 9), ("B", 1), ("C", 5));

        RebalancePlanner.Even(blobs, partitions).Should().Equal(RebalancePlanner.Even(blobs, partitions));
    }

    [Fact]
    public void Even_plans_nothing_for_a_balanced_set()
    {
        var partitions = new[] { P("A", used: 500), P("B", used: 500) };

        RebalancePlanner.Even(Table(("A", 5), ("B", 5)), partitions).Should().BeEmpty();
    }

    [Fact]
    public void Even_honours_the_tolerance_it_is_given()
    {
        var partitions = new[] { P("A", used: 900), P("B", used: 100) };
        var blobs = Table(("A", 9), ("B", 1));

        var loose = RebalancePlanner.Even(blobs, partitions, tolerance: 0.5);
        var tight = RebalancePlanner.Even(blobs, partitions);

        loose.Should().HaveCountLessThan(tight.Count);
        Spread(Simulate(partitions, loose)).Should().BeLessThanOrEqualTo(0.5).And.BeGreaterThan(0.02);
    }

    [Fact]
    public void Even_moves_a_trashed_holder_too()
    {
        // Unlike `rules`, `even` is about bytes, not paths: a trash slot occupies the partition exactly as a
        // live file does and moves with the rest (FS §9 — a trashed file's slot migrates with its blob).
        var partitions = new[] { P("A", used: 900), P("B", used: 100) };
        var blobs = Enumerable.Range(0, 9)
            .Select(i => Blob($"b_A{i:D2}", "A", livePath: null))
            .Append(Blob("b_B00", "B"))
            .ToList();

        RebalancePlanner.Even(blobs, partitions).Should().NotBeEmpty();
    }

    /// <summary>The exact plan, move by move, for a table whose arithmetic is checkable by hand: six 100-byte
    /// blobs on A (60 % of 1000) and two empty partitions, mean 20 %. The greedy takes the largest blob that
    /// does not overshoot the pair it is levelling, and the destination alternates because each move makes the
    /// one it just filled no longer the emptiest.</summary>
    [Fact]
    public void Even_plans_exactly_this_sequence()
    {
        var partitions = new[] { P("A", used: 600), P("B"), P("C") };

        var moves = RebalancePlanner.Even(Table(("A", 6)), partitions);

        moves.Should().Equal(
            new RebalanceMove("b_A00", "A", "C", 100),
            new RebalanceMove("b_A01", "A", "B", 100),
            new RebalanceMove("b_A02", "A", "C", 100),
            new RebalanceMove("b_A03", "A", "B", 100));
        Spread(Simulate(partitions, moves)).Should().Be(0);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary><paramref name="counts"/> blobs of 100 bytes per partition, named so the order is stable.</summary>
    private static IReadOnlyList<RebalanceBlob> Table(params (string Partition, int Count)[] counts) =>
        [.. counts.SelectMany(c => Enumerable.Range(0, c.Count).Select(i => Blob($"b_{c.Partition}{i:D2}", c.Partition)))];

    private static Dictionary<string, (long Used, long Capacity)> Fills(IReadOnlyList<PartitionSnapshot> partitions) =>
        partitions
            .Where(p => p.CapacityBytes is > 0)
            .ToDictionary(p => p.Id, p => (p.UsedBytes, p.CapacityBytes!.Value), StringComparer.Ordinal);

    private static Dictionary<string, (long Used, long Capacity)> Simulate(
        IReadOnlyList<PartitionSnapshot> partitions,
        IEnumerable<RebalanceMove> moves)
    {
        var state = Fills(partitions);
        foreach (var move in moves)
        {
            state[move.From] = (state[move.From].Used - move.Size, state[move.From].Capacity);
            state[move.To] = (state[move.To].Used + move.Size, state[move.To].Capacity);
        }

        return state;
    }

    private static double Spread(Dictionary<string, (long Used, long Capacity)> state)
    {
        var ratios = state.Values.Select(v => (double)v.Used / v.Capacity).ToList();
        return ratios.Max() - ratios.Min();
    }

    private static void AssertSpreadStrictlyDecreases(IReadOnlyList<PartitionSnapshot> partitions, IReadOnlyList<RebalanceMove> moves)
    {
        var spread = Spread(Fills(partitions));
        for (var i = 0; i < moves.Count; i++)
        {
            var next = Spread(Simulate(partitions, moves.Take(i + 1)));
            next.Should().BeLessThan(spread, "move {0} must improve the spread, not just shuffle bytes", i);
            spread = next;
        }
    }
}
