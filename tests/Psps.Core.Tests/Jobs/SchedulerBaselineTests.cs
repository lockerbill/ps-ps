using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Jobs;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Jobs;

/// <summary>The scheduler's last-tick baseline, and the M6 close-out gap it closes (DS §8.9). A baseline
/// kept in memory alone means every restart re-establishes it from <c>now</c>, so a server that was down
/// across its nightly 04:00 sweep never runs that sweep at all — it simply waits for tomorrow's. Persisting
/// the baseline per ENTRY under <c>scheduler.lastTick.&lt;entry&gt;</c> makes the missed occurrence due on
/// the first tick after the restart, while the "no catch-up storm" rule still holds: a week down is one
/// occurrence, not seven.</summary>
public sealed class SchedulerBaselineTests
{
    /// <summary>The default `trash.purgeSchedule`, which is what the brief's 04:00 case is about.</summary>
    private const string Daily4Am = "0 4 * * *";

    /// <summary>29 February, so the other entries cannot fire inside any window these tests use and the
    /// counts below are unambiguously about the one entry under test.</summary>
    private const string Never = "0 5 29 2 *";

    private static readonly DateTimeOffset Day1 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_first_tick_establishes_the_baseline_without_enqueueing_and_persists_it()
    {
        var fixture = new Fixture();

        await fixture.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);

        fixture.Enqueued.Should().BeEmpty("the first tick for an entry only establishes its baseline");
        (await fixture.BaselineAsync(JobKinds.TrashPurge))
            .Should().Be(Day1.AddHours(4).AddSeconds(30), "a baseline that is not stored is lost on restart");
    }

    /// <summary>The gap itself. A fresh instance — a restarted process — reads the baseline the previous one
    /// left behind, sees that yesterday's 04:00 was the last boundary claimed, and enqueues today's.</summary>
    [Fact]
    public async Task A_restart_that_was_down_across_a_boundary_enqueues_the_occurrence_it_missed()
    {
        var store = new InMemoryIndex();
        var before = new Fixture(store);
        await before.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);

        // The process stops here and comes back the next day, after 04:00 has gone by.
        var after = new Fixture(store);
        await after.Scheduler.RunOnceAsync(Day1.AddDays(1).AddHours(4).AddSeconds(40), Ct);

        after.Enqueued.Should().ContainSingle().Which.Kind.Should().Be(JobKinds.TrashPurge);
    }

    [Fact]
    public async Task A_claimed_boundary_is_persisted_so_the_next_restart_does_not_replay_it()
    {
        var store = new InMemoryIndex();
        var before = new Fixture(store);
        await before.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);
        await before.Scheduler.RunOnceAsync(Day1.AddDays(1).AddHours(4).AddSeconds(40), Ct);
        before.Enqueued.Should().HaveCount(1);

        var after = new Fixture(store);
        await after.Scheduler.RunOnceAsync(Day1.AddDays(1).AddHours(5), Ct);

        after.Enqueued.Should().BeEmpty("the boundary was already claimed, and the claim survived the restart");
    }

    /// <summary>The no-catch-up rule, now that the baseline outlives the process: a week down is ONE sweep,
    /// because the claim moves the baseline to <c>now</c> rather than to the boundary it claimed.</summary>
    [Fact]
    public async Task Several_missed_boundaries_are_one_enqueue_not_one_each()
    {
        var store = new InMemoryIndex();
        var before = new Fixture(store);
        await before.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);

        var after = new Fixture(store);
        await after.Scheduler.RunOnceAsync(Day1.AddDays(7).AddHours(4).AddSeconds(40), Ct);
        await after.Scheduler.RunOnceAsync(Day1.AddDays(7).AddHours(5), Ct);

        after.Enqueued.Should().ContainSingle("one run does the work of all the skipped ones");
    }

    /// <summary>Two entries of the same KIND keep separate rows, the same way they keep separate in-memory
    /// baselines: one key per entry, so the weekly full scrub cannot be eaten by the metadata one.</summary>
    [Fact]
    public async Task Every_entry_persists_its_own_baseline()
    {
        var fixture = new Fixture();

        await fixture.Scheduler.RunOnceAsync(Day1, Ct);

        (await fixture.BaselineAsync("scrub-metadata")).Should().Be(Day1);
        (await fixture.BaselineAsync("scrub-full")).Should().Be(Day1);
        (await fixture.BaselineAsync(JobKinds.IndexSnapshot)).Should().Be(Day1);
        (await fixture.BaselineAsync(JobKinds.UploadCleanup)).Should().Be(Day1);
    }

    /// <summary>A store that cannot be read must not take the runner loop down, and must not stop the sweep
    /// either: the entry falls back to the in-memory baseline it has always had.</summary>
    [Fact]
    public async Task A_store_that_throws_falls_back_to_the_in_memory_baseline()
    {
        var fixture = new Fixture(new ThrowingBaselineStore());

        await fixture.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);
        await fixture.Scheduler.RunOnceAsync(Day1.AddDays(1).AddHours(4).AddSeconds(40), Ct);

        fixture.Enqueued.Should().ContainSingle().Which.Kind.Should().Be(JobKinds.TrashPurge);
        fixture.Log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    /// <summary>A stored value that is not a timestamp (a hand-edited row) is treated as no baseline at all,
    /// which is the M6 behaviour and never an exception.</summary>
    [Fact]
    public async Task An_unreadable_stored_baseline_is_re_established_from_now()
    {
        var store = new InMemoryIndex();
        await ((ISettingsRepository)store).SetAsync($"scheduler.lastTick.{JobKinds.TrashPurge}", "\"not a timestamp\"", Ct);
        var fixture = new Fixture(store);

        await fixture.Scheduler.RunOnceAsync(Day1.AddHours(4).AddSeconds(30), Ct);

        fixture.Enqueued.Should().BeEmpty();
        (await fixture.BaselineAsync(JobKinds.TrashPurge)).Should().Be(Day1.AddHours(4).AddSeconds(30));
    }

    private sealed class ThrowingBaselineStore : ISchedulerBaselineStore
    {
        public Task<DateTimeOffset?> GetAsync(string entry, CancellationToken ct) =>
            throw new InvalidOperationException("the index is not readable right now");

        public Task SetAsync(string entry, DateTimeOffset lastTick, CancellationToken ct) =>
            throw new InvalidOperationException("the index is not writable right now");
    }

    private sealed class Fixture
    {
        private readonly InMemoryIndex? _index;

        public Fixture()
            : this(new InMemoryIndex())
        {
        }

        public Fixture(InMemoryIndex index)
            : this(new SettingsSchedulerBaselineStore(index)) => _index = index;

        public Fixture(ISchedulerBaselineStore baselines)
        {
            var settings = new FakePspsSettings();
            settings.Current.Trash.PurgeSchedule = Daily4Am;
            settings.Current.Upload.CleanupSchedule = Never;
            settings.Current.Integrity.MetadataScrubSchedule = Never;
            settings.Current.Integrity.FullScrubSchedule = Never;
            settings.Current.Index.SnapshotSchedule = Never;
            Scheduler = new SchedulerService(
                (request, _) =>
                {
                    Enqueued.Add(request);
                    return Task.CompletedTask;
                },
                settings,
                baselines,
                Log);
        }

        public List<EnqueueJob> Enqueued { get; } = [];

        public CapturingLogger<SchedulerService> Log { get; } = new();

        public SchedulerService Scheduler { get; }

        public async Task<DateTimeOffset?> BaselineAsync(string entry) =>
            await new SettingsSchedulerBaselineStore(_index!).GetAsync(entry, Ct);
    }
}
