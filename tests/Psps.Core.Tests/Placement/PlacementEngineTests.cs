using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Placement;

namespace Psps.Core.Tests.Placement;

public sealed class PlacementEngineTests
{
    private static readonly PlacementEngine Engine = new();
    private static readonly RuleMatch NoMatch = new(null, null, null, null, null);

    private static PartitionSnapshot P(
        string id,
        string name,
        PartitionState state = PartitionState.Active,
        IReadOnlyList<string>? tags = null,
        int priority = 0,
        long? capacity = 1_000_000_000,
        long used = 0,
        long reserved = 0,
        long headroomBytes = 0,
        double headroomPercent = 0) =>
        new(id, name, state, tags ?? [], priority, capacity, used, reserved, headroomBytes, headroomPercent);

    private static PlacementRule R(
        string name,
        int ordinal,
        IReadOnlyList<RuleTarget> targets,
        RuleFallback fallback = RuleFallback.MostFree,
        RuleMatch? match = null,
        bool enabled = true) =>
        new($"r_{name}", ordinal, name, enabled, match ?? NoMatch, targets, fallback);

    private static PlacementRequest Req(string path = "/vol/file.txt", long? size = null, string? overridePartition = null, string? exclude = null) =>
        new(VirtualPath.Parse(path), size, overridePartition, exclude);

    [Fact]
    public void No_rules_use_default_most_free_order_with_priority_and_name_tiebreaks()
    {
        var alpha = P("p1", "alpha", priority: 5, capacity: 300);
        var zeta = P("p2", "zeta", priority: 5, capacity: 300);
        var mid = P("p3", "mid", priority: 1, capacity: 300);
        var lowFree = P("p4", "low-free", priority: 9, capacity: 100);

        var result = Engine.Choose(Req(), [lowFree, mid, zeta, alpha], []);

        result.MatchedRule.Should().BeNull();
        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1", "p2", "p3", "p4");
    }

    [Fact]
    public void Rule_matches_by_path_prefix()
    {
        var p1 = P("p1", "drive");
        var rule = R("photos-prefix", 0, [new RuleTarget("p1", null)], match: NoMatch with { PathPrefix = "/photos/" });

        var matched = Engine.Choose(Req("/photos/img.jpg"), [p1], [rule]);
        var unmatched = Engine.Choose(Req("/docs/file.txt"), [p1], [rule]);

        matched.MatchedRule.Should().Be(rule);
        matched.Candidates[0].Partition.Id.Should().Be("p1");
        unmatched.MatchedRule.Should().BeNull();
    }

    [Theory]
    [InlineData("/photos/a.raw", true)]
    [InlineData("/photos/x/y/a.raw", true)]
    [InlineData("/photos/a.jpg", false)]
    [InlineData("/video/a.raw", false)]
    public void Rule_matches_by_glob(string path, bool expectMatch)
    {
        var p1 = P("p1", "drive");
        var rule = R("raws", 0, [new RuleTarget("p1", null)], match: NoMatch with { PathGlob = "/photos/**/*.raw" });

        var result = Engine.Choose(Req(path), [p1], [rule]);

        (result.MatchedRule == rule).Should().Be(expectMatch);
    }

    [Theory]
    [InlineData("/vol/file.jpg", true)]
    [InlineData("/vol/file.JPG", true)]
    [InlineData("/vol/file.png", false)]
    [InlineData("/vol/file", false)]
    public void Rule_matches_extension_case_insensitively(string path, bool expectMatch)
    {
        var p1 = P("p1", "drive");
        var rule = R("images", 0, [new RuleTarget("p1", null)], match: NoMatch with { Extensions = ["jpg", "jpeg"] });

        var result = Engine.Choose(Req(path), [p1], [rule]);

        (result.MatchedRule == rule).Should().Be(expectMatch);
    }

    [Theory]
    [InlineData(100L, true)]
    [InlineData(200L, true)]
    [InlineData(99L, false)]
    [InlineData(201L, false)]
    public void Rule_matches_size_window_inclusive(long size, bool expectMatch)
    {
        var p1 = P("p1", "drive");
        var rule = R("mid-size", 0, [new RuleTarget("p1", null)], match: NoMatch with { MinSize = 100, MaxSize = 200 });

        var result = Engine.Choose(Req(size: size), [p1], [rule]);

        (result.MatchedRule == rule).Should().Be(expectMatch);
    }

    [Theory]
    [InlineData("/photos/a.raw", 150L, true)] // prefix, extension and size all satisfied
    [InlineData("/video/a.raw", 150L, false)] // prefix fails
    [InlineData("/photos/a.jpg", 150L, false)] // extension fails
    [InlineData("/photos/a.raw", 500L, false)] // size fails
    public void Rule_requires_all_present_conditions_to_hold(string path, long size, bool expectMatch)
    {
        var p1 = P("p1", "drive");
        var rule = R(
            "stacked",
            0,
            [new RuleTarget("p1", null)],
            match: NoMatch with { PathPrefix = "/photos/", Extensions = ["raw"], MinSize = 100, MaxSize = 200 });

        var result = Engine.Choose(Req(path, size), [p1], [rule]);

        (result.MatchedRule == rule).Should().Be(expectMatch);
    }

    [Fact]
    public void Empty_extensions_list_imposes_no_restriction()
    {
        var p1 = P("p1", "drive");
        var rule = R("any-ext", 0, [new RuleTarget("p1", null)], match: NoMatch with { Extensions = [] });

        var result = Engine.Choose(Req("/vol/file.anything"), [p1], [rule]);

        result.MatchedRule.Should().Be(rule);
    }

    [Fact]
    public void Unknown_size_skips_size_bounded_rules_and_the_free_filter()
    {
        var tiny = P("p1", "tiny", capacity: 10); // would fail any real size filter
        var rule = R("min100", 0, [new RuleTarget("p1", null)], match: NoMatch with { MinSize = 100 });

        var result = Engine.Choose(Req(size: null), [tiny], [rule]);

        result.MatchedRule.Should().BeNull(); // MinSize present, Size unknown => rule skipped
        result.Candidates.Should().ContainSingle(c => c.Partition.Id == "p1"); // free filter also skipped
    }

    [Fact]
    public void Tag_targets_expand_in_free_then_priority_then_name_order()
    {
        var b = P("p1", "b", tags: ["free-tier"], priority: 0, capacity: 100);
        var a = P("p2", "a", tags: ["free-tier"], priority: 5, capacity: 100);
        var c = P("p3", "c", tags: ["free-tier"], priority: 0, capacity: 50);
        var other = P("p4", "z-other", capacity: 1000);
        var rule = R("free-tier", 0, [new RuleTarget(null, "free-tier")]);

        var result = Engine.Choose(Req(), [b, a, c, other], [rule]);

        result.Candidates.Select(x => x.Partition.Id).Should().Equal("p2", "p1", "p3", "p4");
    }

    [Fact]
    public void Dedup_keeps_first_occurrence()
    {
        var p1 = P("p1", "explicit", tags: ["free-tier"], capacity: 100);
        var p2 = P("p2", "via-tag", tags: ["free-tier"], capacity: 200);
        var rule = R("dedup", 0, [new RuleTarget("p1", null), new RuleTarget(null, "free-tier")], fallback: RuleFallback.Fail);

        var result = Engine.Choose(Req(), [p1, p2], [rule]);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1", "p2");
    }

    [Fact]
    public void MostFree_fallback_appends_remaining_active_partitions()
    {
        var p1 = P("p1", "targeted", capacity: 50);
        var p2 = P("p2", "other-active", capacity: 500);
        var p3 = P("p3", "disabled", state: PartitionState.Disabled, capacity: 999);
        var rule = R("append", 0, [new RuleTarget("p1", null)]);

        var result = Engine.Choose(Req(), [p1, p2, p3], [rule]);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1", "p2");
        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Fail_fallback_rejects_untargeted_active_partitions_by_rule_name()
    {
        var p1 = P("p1", "targeted", capacity: 100);
        var p2 = P("p2", "not-targeted", capacity: 500);
        var p3 = P("p3", "readonly", state: PartitionState.ReadOnly, capacity: 999);
        var rule = R("cold", 0, [new RuleTarget("p1", null)], fallback: RuleFallback.Fail);

        var result = Engine.Choose(Req(), [p1, p2, p3], [rule]);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1");
        result.Rejected.Should().ContainSingle();
        result.Rejected[0].Partition.Id.Should().Be("p2");
        result.Rejected[0].Reason.Should().Be("not a target of rule cold");
    }

    [Fact]
    public void NonActive_targets_are_rejected_with_state_reasons()
    {
        var readOnly = P("p1", "ro", state: PartitionState.ReadOnly);
        var disabled = P("p2", "dis", state: PartitionState.Disabled);
        var unreachable = P("p3", "unr", state: PartitionState.Unreachable);
        var draining = P("p4", "drain", state: PartitionState.Draining);
        var rule = R(
            "states",
            0,
            [new RuleTarget("p1", null), new RuleTarget("p2", null), new RuleTarget("p3", null), new RuleTarget("p4", null)],
            fallback: RuleFallback.Fail);

        var result = Engine.Choose(Req(), [readOnly, disabled, unreachable, draining], [rule]);

        result.Candidates.Should().BeEmpty();
        result.Rejected.Should().HaveCount(4);
        result.Rejected.Select(r => r.Reason).Should().Equal("state readonly", "state disabled", "state unreachable", "state draining");
    }

    [Fact]
    public void ExcludePartitionId_is_rejected_as_excluded()
    {
        var p1 = P("p1", "a", capacity: 100);
        var p2 = P("p2", "b", capacity: 100);
        var rule = R("both", 0, [new RuleTarget("p1", null), new RuleTarget("p2", null)], fallback: RuleFallback.Fail);

        var result = Engine.Choose(Req(exclude: "p1"), [p1, p2], [rule]);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p2");
        result.Rejected.Should().ContainSingle(r => r.Partition.Id == "p1" && r.Reason == "excluded");
    }

    [Fact]
    public void Override_selects_only_that_partition()
    {
        var p1 = P("p1", "target", capacity: 1000);
        var p2 = P("p2", "other", capacity: 1000);
        var rule = R("ignored", 0, [new RuleTarget("p2", null)]);

        var result = Engine.Choose(Req(overridePartition: "p1"), [p1, p2], [rule]);

        result.MatchedRule.Should().BeNull();
        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1");
        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Override_to_a_readonly_partition_is_reported_and_only_that_partition()
    {
        var p1 = P("p1", "readonly-target", state: PartitionState.ReadOnly);
        var p2 = P("p2", "other", capacity: 1000);

        var result = Engine.Choose(Req(overridePartition: "p1"), [p1, p2], []);

        result.Candidates.Should().BeEmpty();
        result.Rejected.Should().ContainSingle();
        result.Rejected[0].Partition.Id.Should().Be("p1");
        result.Rejected[0].Reason.Should().Be("state readonly");
    }

    [Fact]
    public void Override_may_reference_partition_by_name()
    {
        var p1 = P("p1", "by-name", capacity: 1000);

        var result = Engine.Choose(Req(overridePartition: "by-name"), [p1], []);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1");
    }

    [Fact]
    public void Unknown_override_yields_no_candidates_and_no_rejections()
    {
        var p1 = P("p1", "a");

        var result = Engine.Choose(Req(overridePartition: "does-not-exist"), [p1], []);

        result.MatchedRule.Should().BeNull();
        result.Candidates.Should().BeEmpty();
        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Capacity_null_is_unlimited_and_never_size_filtered()
    {
        var unlimited = P("p1", "unlimited", capacity: null);
        var limited = P("p2", "limited", capacity: 1000);

        var result = Engine.Choose(Req(size: 999_999_999), [unlimited, limited], []);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1");
        result.Rejected.Should().ContainSingle(r => r.Partition.Id == "p2");
    }

    [Fact]
    public void Null_free_sorts_first_as_infinite()
    {
        var unlimited = P("p1", "unlimited", capacity: null);
        var limited = P("p2", "limited", capacity: 500);

        var result = Engine.Choose(Req(), [limited, unlimited], []);

        result.Candidates.Select(c => c.Partition.Id).Should().Equal("p1", "p2");
    }

    [Theory]
    [InlineData(100L, 50.0, 500L)] // percent-based headroom (500) wins over bytes (100)
    [InlineData(300L, 1.0, 300L)] // bytes-based headroom (300) wins over percent (10)
    public void FreeBytes_headroom_is_max_of_bytes_and_percent(long headroomBytes, double headroomPercent, long expectedHeadroom)
    {
        var snapshot = new PartitionSnapshot("p1", "a", PartitionState.Active, [], 0, 1000, 0, 0, headroomBytes, headroomPercent);

        snapshot.FreeBytes.Should().Be(1000 - expectedHeadroom);
    }

    [Fact]
    public void FreeBytes_is_null_when_capacity_is_null()
    {
        var snapshot = new PartitionSnapshot("p1", "a", PartitionState.Active, [], 0, null, 0, 0, 0, 0);

        snapshot.FreeBytes.Should().BeNull();
    }

    [Theory]
    // reported only; override wins over reported; a shrink caps the override; a shrink caps the reported
    // figure; a shrink alone is still a real ceiling; nothing known at all is the only "unlimited".
    [InlineData(1000L, null, null, 1000L)]
    [InlineData(1000L, 800L, null, 800L)]
    [InlineData(1000L, 800L, 200L, 200L)]
    [InlineData(1000L, null, 200L, 200L)]
    [InlineData(null, null, 200L, 200L)]
    [InlineData(null, null, null, null)]
    // a shrink ABOVE the capacity in force never raises it
    [InlineData(1000L, 800L, 900L, 800L)]
    public void Snapshot_capacity_is_the_effective_capacity(long? reported, long? overrideBytes, long? shrunk, long? expected)
    {
        var partition = new Partition
        {
            Id = "n_1",
            Name = "a",
            Provider = "fake",
            CapacityBytes = reported,
            CapacityOverrideBytes = overrideBytes,
            CapacityShrunkBytes = shrunk,
            HeadroomBytes = 0,
            HeadroomPercent = 0,
        };

        partition.EffectiveCapacityBytes().Should().Be(expected);
        PartitionSnapshot.From(partition).CapacityBytes.Should().Be(expected);
        PartitionSnapshot.From(partition).FreeBytes.Should().Be(expected);
    }

    [Fact]
    public void A_capacity_shrink_takes_the_partition_out_of_the_running()
    {
        var partition = new Partition
        {
            Id = "n_1",
            Name = "shrunk",
            Provider = "fake",
            CapacityOverrideBytes = 1_000_000,
            UsedBytes = 4096,
            HeadroomBytes = 0,
            HeadroomPercent = 0,
        };
        var before = Engine.Choose(Req(size: 4096), [PartitionSnapshot.From(partition)], []);
        before.Candidates.Should().ContainSingle();

        // What RecordHealthAsync(shrinkCapacityToUsed: true) writes after a provider quota error.
        partition.CapacityShrunkBytes = partition.UsedBytes;

        var after = Engine.Choose(Req(size: 4096), [PartitionSnapshot.From(partition)], []);

        after.Candidates.Should().BeEmpty();
        after.Rejected.Should().ContainSingle().Which.Reason.Should().Be("free 0 B < 4.0 KiB");
    }

    [Fact]
    public void Rejection_reason_uses_IEC_units_with_one_decimal()
    {
        const long oneGiB = 1024L * 1024 * 1024;
        var p1 = P("p1", "small", capacity: oneGiB);

        var result = Engine.Choose(Req(size: 2 * oneGiB), [p1], []);

        result.Rejected.Should().ContainSingle();
        result.Rejected[0].Reason.Should().Be("free 1.0 GiB < 2.0 GiB");
    }

    [Fact]
    public void Disabled_rule_is_skipped()
    {
        var p1 = P("p1", "a");
        var p2 = P("p2", "b");
        var disabledRule = R("disabled-rule", 0, [new RuleTarget("p1", null)], enabled: false);
        var enabledRule = R("enabled-rule", 1, [new RuleTarget("p2", null)]);

        var result = Engine.Choose(Req(), [p1, p2], [disabledRule, enabledRule]);

        result.MatchedRule.Should().Be(enabledRule);
        result.Candidates[0].Partition.Id.Should().Be("p2");
    }

    [Fact]
    public void First_matching_rule_by_ordinal_wins_regardless_of_list_order()
    {
        var p1 = P("p1", "a");
        var p2 = P("p2", "b");
        var laterOrdinal = R("later", 5, [new RuleTarget("p1", null)]);
        var earlierOrdinal = R("earlier", 1, [new RuleTarget("p2", null)]);

        var result = Engine.Choose(Req(), [p1, p2], [laterOrdinal, earlierOrdinal]);

        result.MatchedRule.Should().Be(earlierOrdinal);
        result.Candidates[0].Partition.Id.Should().Be("p2");
    }
}
