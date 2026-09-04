using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Placement;

namespace Psps.Index.Tests;

public sealed class PlacementRuleRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    [Fact]
    public async Task ReplaceAllAsync_round_trips_match_and_targets_assigns_ids_and_renumbers_ordinals()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPlacementRuleRepository>();

        var rules = new List<PlacementRule>
        {
            new(
                Id: string.Empty,
                Ordinal: 99,
                Name: "hot-photos",
                Enabled: true,
                Match: new RuleMatch(PathPrefix: "/photos", PathGlob: "**/*.jpg", Extensions: ["jpg", "png"], MinSize: 1024, MaxSize: 10_000_000),
                Targets: [new RuleTarget(Partition: "fast-ssd", Tag: null), new RuleTarget(Partition: null, Tag: "hot")],
                Fallback: RuleFallback.Fail),
            new(
                Id: string.Empty,
                Ordinal: 3,
                Name: "cold-archive",
                Enabled: false,
                Match: new RuleMatch(PathPrefix: null, PathGlob: null, Extensions: null, MinSize: null, MaxSize: null),
                Targets: [],
                Fallback: RuleFallback.MostFree),
        };

        await repo.ReplaceAllAsync(rules, CancellationToken.None);

        var stored = await repo.GetAllAsync(CancellationToken.None);

        stored.Should().HaveCount(2);
        stored.Select(r => r.Ordinal).Should().BeEquivalentTo([0, 1]);
        stored.Select(r => r.Id).Should().OnlyContain(id => id.StartsWith("r_", StringComparison.Ordinal));
        stored.Select(r => r.Id).Should().OnlyHaveUniqueItems();

        var hot = stored.Single(r => r.Name == "hot-photos");
        hot.Ordinal.Should().Be(0);
        hot.Enabled.Should().BeTrue();
        hot.Fallback.Should().Be(RuleFallback.Fail);
        hot.Match.PathPrefix.Should().Be("/photos");
        hot.Match.PathGlob.Should().Be("**/*.jpg");
        hot.Match.Extensions.Should().BeEquivalentTo(["jpg", "png"]);
        hot.Match.MinSize.Should().Be(1024);
        hot.Match.MaxSize.Should().Be(10_000_000);
        hot.Targets.Should().BeEquivalentTo(
            [new RuleTarget(Partition: "fast-ssd", Tag: null), new RuleTarget(Partition: null, Tag: "hot")],
            options => options.WithStrictOrdering());

        var cold = stored.Single(r => r.Name == "cold-archive");
        cold.Ordinal.Should().Be(1);
        cold.Enabled.Should().BeFalse();
        cold.Fallback.Should().Be(RuleFallback.MostFree);
        cold.Match.PathPrefix.Should().BeNull();
        cold.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task ReplaceAllAsync_is_atomic_and_old_rules_are_gone_after_a_smaller_replacement()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPlacementRuleRepository>();

        await repo.ReplaceAllAsync(
            [
                NewRule("first"),
                NewRule("second"),
                NewRule("third"),
            ],
            CancellationToken.None);

        var firstGeneration = await repo.GetAllAsync(CancellationToken.None);
        firstGeneration.Should().HaveCount(3);
        var oldIds = firstGeneration.Select(r => r.Id).ToList();

        await repo.ReplaceAllAsync([NewRule("only")], CancellationToken.None);

        var secondGeneration = await repo.GetAllAsync(CancellationToken.None);
        secondGeneration.Should().HaveCount(1);
        secondGeneration[0].Name.Should().Be("only");
        secondGeneration[0].Ordinal.Should().Be(0);
        secondGeneration.Select(r => r.Id).Should().NotIntersectWith(oldIds);
    }

    private static PlacementRule NewRule(string name) =>
        new(
            Id: string.Empty,
            Ordinal: 0,
            Name: name,
            Enabled: true,
            Match: new RuleMatch(null, null, null, null, null),
            Targets: [],
            Fallback: RuleFallback.MostFree);
}
