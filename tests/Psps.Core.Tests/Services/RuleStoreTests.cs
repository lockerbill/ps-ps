using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Placement;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

public sealed class RuleStoreTests
{
    [Fact]
    public async Task GetAsync_returns_an_empty_list_when_nothing_is_configured()
    {
        var harness = new ServiceTestHarness();

        (await harness.Rules.GetAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetAsync_serves_the_cached_list_until_it_is_invalidated()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1", capacityBytes: 1000);
        var ct = TestContext.Current.CancellationToken;

        await harness.Rules.GetAsync(ct);

        // Written straight to the repository, behind the store's back: only an invalidation may reveal it.
        await ((IPlacementRuleRepository)harness.Index).ReplaceAllAsync([Rule("late", "p1")], ct);
        (await harness.Rules.GetAsync(ct)).Should().BeEmpty();

        harness.Rules.Invalidate();
        (await harness.Rules.GetAsync(ct)).Should().ContainSingle().Which.Name.Should().Be("late");
    }

    [Fact]
    public async Task ReplaceAsync_stores_the_rules_with_ids_and_ordinals_and_refreshes_the_cache()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1", capacityBytes: 1000);
        var ct = TestContext.Current.CancellationToken;

        await harness.Rules.GetAsync(ct);
        await harness.Rules.ReplaceAsync([Rule("first", "p1"), Rule("second", "p1")], ct);

        var stored = await harness.Rules.GetAsync(ct);
        stored.Select(r => r.Name).Should().Equal("first", "second");
        stored.Select(r => r.Ordinal).Should().Equal(0, 1);
        stored.Should().OnlyContain(r => r.Id.StartsWith("r_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplaceAsync_rejects_rules_that_do_not_validate_and_writes_nothing()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1", capacityBytes: 1000);
        var ct = TestContext.Current.CancellationToken;

        await harness.Rules.ReplaceAsync([Rule("keep", "p1")], ct);

        var act = () => harness.Rules.ReplaceAsync([Rule("bad", "does-not-exist")], ct);

        var exception = await act.Should().ThrowAsync<RuleValidationException>();
        exception.Which.Code.Should().Be("RuleValidation");
        var problems = (IReadOnlyList<string>)exception.Which.Details!["problems"]!;
        problems.Should().ContainSingle().Which.Should().Contain("does-not-exist");

        (await harness.Rules.GetAsync(ct)).Should().ContainSingle().Which.Name.Should().Be("keep");
    }

    [Fact]
    public void TrySet_refuses_a_publish_that_started_before_an_invalidation()
    {
        var cache = new RuleCache();
        var (_, versionSeenByTheLoad) = cache.Read();

        // A PUT /v1/rules lands while the load above is still waiting on the database.
        cache.Invalidate();

        cache.TrySet([Rule("stale", "p1")], versionSeenByTheLoad).Should().BeFalse();
        cache.Read().Rules.Should().BeNull("a stale list must not be resurrected into the cache");

        var (_, currentVersion) = cache.Read();
        cache.TrySet([Rule("fresh", "p1")], currentVersion).Should().BeTrue();
        cache.Read().Rules.Should().ContainSingle().Which.Name.Should().Be("fresh");
    }

    private static PlacementRule Rule(string name, string targetPartition) => new(
        "",
        0,
        name,
        Enabled: true,
        new RuleMatch(null, null, null, null, null),
        [new RuleTarget(targetPartition, null)],
        RuleFallback.MostFree);
}
