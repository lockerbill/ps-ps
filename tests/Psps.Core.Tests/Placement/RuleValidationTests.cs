using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Placement;

namespace Psps.Core.Tests.Placement;

public sealed class RuleValidationTests
{
    private static readonly RuleMatch NoMatch = new(null, null, null, null, null);

    private static PartitionSnapshot Partition(string id, string name, IReadOnlyList<string>? tags = null) =>
        new(id, name, PartitionState.Active, tags ?? [], 0, 1_000_000_000, 0, 0, 0, 0);

    private static PlacementRule Rule(
        string name,
        int ordinal = 0,
        RuleMatch? match = null,
        IReadOnlyList<RuleTarget>? targets = null,
        RuleFallback fallback = RuleFallback.MostFree,
        bool enabled = true) =>
        new($"r_{ordinal}", ordinal, name, enabled, match ?? NoMatch, targets ?? [], fallback);

    private static readonly IReadOnlyList<PartitionSnapshot> OnePartition = [Partition("p1", "gdrive-bill", ["free-tier"])];

    [Fact]
    public void Valid_ruleset_has_no_problems()
    {
        var rules = new[] { Rule("photos", targets: [new RuleTarget("gdrive-bill", null)]) };

        PlacementEngine.Validate(rules, OnePartition).Should().BeEmpty();
    }

    [Fact]
    public void Unknown_partition_target_names_the_rule()
    {
        var rules = new[] { Rule("photos", targets: [new RuleTarget("no-such-partition", null)]) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("photos") && p.Contains("no-such-partition"));
    }

    [Fact]
    public void Partition_target_may_reference_an_id_instead_of_a_name()
    {
        var rules = new[] { Rule("photos", targets: [new RuleTarget("p1", null)]) };

        PlacementEngine.Validate(rules, OnePartition).Should().BeEmpty();
    }

    [Fact]
    public void Unknown_tag_names_the_rule()
    {
        var rules = new[] { Rule("backups", targets: [new RuleTarget(null, "cold-storage")]) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("backups") && p.Contains("cold-storage"));
    }

    [Fact]
    public void Fail_fallback_with_empty_targets_is_a_problem()
    {
        var rules = new[] { Rule("archive", fallback: RuleFallback.Fail) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("archive") && p.Contains("fail"));
    }

    [Fact]
    public void Target_with_both_partition_and_tag_is_a_problem()
    {
        var rules = new[] { Rule("photos", targets: [new RuleTarget("p1", "free-tier")]) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("photos") && p.Contains("exactly one"));
    }

    [Fact]
    public void Target_with_neither_partition_nor_tag_is_a_problem()
    {
        var rules = new[] { Rule("photos", targets: [new RuleTarget(null, null)]) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("photos") && p.Contains("exactly one"));
    }

    [Fact]
    public void Invalid_glob_is_a_problem()
    {
        var rules = new[] { Rule("raws", match: NoMatch with { PathGlob = "/photos/[z-a]/*.raw" }) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("raws") && p.Contains("invalid glob"));
    }

    [Fact]
    public void Unterminated_bracket_glob_is_a_single_problem_naming_the_rule_and_glob()
    {
        var rules = new[] { Rule("raws", match: NoMatch with { PathGlob = "/photos/[abc" }) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p =>
            p.Contains("raws") && p.Contains("/photos/[abc") && p.Contains("invalid glob") && p.Contains("unterminated"));
    }

    [Fact]
    public void Terminated_bracket_glob_is_valid()
    {
        var rules = new[] { Rule("raws", match: NoMatch with { PathGlob = "/photos/[abc]/*.raw" }) };

        PlacementEngine.Validate(rules, OnePartition).Should().BeEmpty();
    }

    [Fact]
    public void MinSize_greater_than_MaxSize_is_a_problem()
    {
        var rules = new[] { Rule("small", match: NoMatch with { MinSize = 100, MaxSize = 50 }) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("small") && p.Contains("minSize > maxSize"));
    }

    [Theory]
    [InlineData(-1L, null)]
    [InlineData(null, -1L)]
    public void Negative_sizes_are_a_problem(long? min, long? max)
    {
        var rules = new[] { Rule("neg", match: NoMatch with { MinSize = min, MaxSize = max }) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("neg") && p.Contains("negative"));
    }

    [Fact]
    public void Duplicate_rule_names_are_a_problem()
    {
        var rules = new[] { Rule("photos", ordinal: 0), Rule("photos", ordinal: 1) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains("duplicate") && p.Contains("photos"));
    }

    [Fact]
    public void Empty_rule_name_is_a_problem()
    {
        var rules = new[] { Rule("", ordinal: 3) };

        var problems = PlacementEngine.Validate(rules, OnePartition);

        problems.Should().ContainSingle(p => p.Contains('3'));
    }

    [Fact]
    public void Ordinal_gaps_are_not_a_problem()
    {
        var rules = new[] { Rule("a", ordinal: 0), Rule("b", ordinal: 7) };

        PlacementEngine.Validate(rules, OnePartition).Should().BeEmpty();
    }
}
