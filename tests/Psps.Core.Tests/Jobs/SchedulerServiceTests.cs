using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Jobs;

/// <summary>The cron tick (DS §8.9): which scheduled kind fires when, and the three things that must never
/// happen — a catch-up storm after a restart, a second instance of a singleton, and a bad cron expression
/// taking the runner loop down.</summary>
public sealed class SchedulerServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RunOnceAsync_enqueues_nothing_before_the_first_boundary()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(5), ct);

        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(0);
    }

    [Fact]
    public async Task RunOnceAsync_enqueues_once_per_cron_boundary()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);

        // Still the same occurrence: :10 has fired and :20 has not arrived.
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(15), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);

        await fixture.FinishAsync(ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(20).AddSeconds(1), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(2);
    }

    [Fact]
    public async Task An_active_instance_suppresses_the_enqueue()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.UploadCleanup, new object(), [], []), ct);

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);

        // The one that was already queued, and no second one.
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_suppressed_occurrence_is_not_retried_on_the_next_tick()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.UploadCleanup, new object(), [], []), ct);

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);
        await fixture.FinishAsync(ct);

        // :10 was skipped because an instance was active; it is gone by :15, but the occurrence has passed.
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(15), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);
    }

    [Fact]
    public async Task An_invalid_cron_is_warned_about_once_and_that_kind_is_skipped()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Upload.CleanupSchedule = "every ten minutes please";

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(20).AddSeconds(1), ct);

        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(0);
        fixture.Log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("upload-cleanup");
    }

    [Fact]
    public async Task An_invalid_cron_does_not_stop_the_other_kinds()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Upload.CleanupSchedule = "nonsense";
        fixture.Settings.Current.Trash.PurgeSchedule = "*/5 * * * *";

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(5).AddSeconds(1), ct);

        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(0);
        (await fixture.CountAsync(JobKinds.TrashPurge, ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_corrected_cron_starts_firing_again()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Upload.CleanupSchedule = "nonsense";

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        fixture.Settings.Current.Upload.CleanupSchedule = "*/10 * * * *";

        // The baseline is only taken now, so the boundary that has already gone by is not replayed.
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(5), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(0);

        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);
    }

    [Fact]
    public async Task A_restart_takes_its_baseline_from_now_rather_than_replaying_missed_occurrences()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        // A process that has been down for a day: the first tick must not enqueue 144 sweeps.
        await fixture.Scheduler.RunOnceAsync(Start.AddDays(1), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(0);

        await fixture.Scheduler.RunOnceAsync(Start.AddDays(1).AddMinutes(10).AddSeconds(1), ct);
        (await fixture.CountAsync(JobKinds.UploadCleanup, ct)).Should().Be(1);
    }

    [Fact]
    public async Task Trash_purge_follows_its_own_schedule()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        // The default "0 4 * * *".
        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddHours(3), ct);
        (await fixture.CountAsync(JobKinds.TrashPurge, ct)).Should().Be(0);

        await fixture.Scheduler.RunOnceAsync(Start.AddHours(4).AddMinutes(1), ct);
        (await fixture.CountAsync(JobKinds.TrashPurge, ct)).Should().Be(1);
    }

    [Fact]
    public async Task Scheduled_jobs_declare_no_partitions_and_no_locked_prefixes()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(10).AddSeconds(1), ct);

        var page = await ((IJobRepository)fixture.Index).ListAsync(null, JobKinds.UploadCleanup, null, 10, ct);
        var job = page.Items.Should().ContainSingle().Subject;
        job.PartitionIdsJson.Should().Be("[]");
        job.LockedPrefixesJson.Should().Be("[]");
    }

    /// <summary>I-5. The scheduler is a singleton, and the runner loop is not the only thing that ticks it:
    /// the Scenario 5 acceptance test drives <c>RunOnceAsync</c> in a tight loop on the very instance the
    /// hosted loop is ticking once a second. Concurrent writes to a plain <c>Dictionary</c> do not merely
    /// lose an entry — they can corrupt a bucket chain and leave a later <c>TryGetValue</c> spinning for
    /// ever, which reads in CI as a hung run rather than a failure. So the boundary claim is taken under a
    /// lock and exactly one caller per kind wins it; the enqueue itself stays outside the lock.</summary>
    [Fact]
    public async Task Concurrent_ticks_never_throw_and_claim_each_boundary_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new Lock();
        var enqueued = new List<string>();

        // The enqueue is this test's own delegate rather than the in-memory index, so what is under test is
        // the scheduler's state and nothing else.
        var scheduler = new SchedulerService(
            (request, _) =>
            {
                lock (gate)
                {
                    enqueued.Add(request.Kind);
                }

                return Task.CompletedTask;
            },
            new FakePspsSettings(),
            new FakeSchedulerBaselineStore(),
            new CapturingLogger<SchedulerService>());

        await scheduler.RunOnceAsync(Start, ct);

        // Ten boundaries, fifty callers each, all released at the same instant: without the lock the
        // check-then-set is a plain read-modify-write and several callers claim the same occurrence.
        for (var boundary = 1; boundary <= 10; boundary++)
        {
            var crossed = Start.AddMinutes(10 * boundary).AddSeconds(1);
            using var start = new Barrier(50);
            await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(
                () =>
                {
                    start.SignalAndWait(ct);
                    return scheduler.RunOnceAsync(crossed, ct);
                },
                ct)));
        }

        lock (gate)
        {
            enqueued.Should().HaveCount(10).And.OnlyContain(kind => kind == JobKinds.UploadCleanup);
        }
    }

    [Fact]
    public async Task The_metadata_scrub_entry_enqueues_a_metadata_scrub()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Integrity.MetadataScrubSchedule = "* * * * *";

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(1).AddSeconds(1), ct);

        var parameters = await fixture.ScrubParamsAsync(ct);
        parameters.Should().ContainSingle().Which.Level.Should().Be(ScrubLevels.Metadata);
        parameters[0].SamplePercent.Should().BeNull("a metadata sweep is cheap enough to do in full");
        parameters[0].PartitionId.Should().BeNull();
    }

    [Fact]
    public async Task The_full_scrub_entry_carries_the_configured_sample_percentage()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Integrity.FullScrubSchedule = "* * * * *";

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(1).AddSeconds(1), ct);

        var parameters = await fixture.ScrubParamsAsync(ct);
        var scrub = parameters.Should().ContainSingle().Subject;
        scrub.Level.Should().Be(ScrubLevels.Full);
        scrub.SamplePercent.Should().Be(2, "the default integrity.fullScrubSamplePercent");
    }

    /// <summary>Two entries of the SAME kind. Keying the baseline by kind would let whichever entry is
    /// evaluated first consume the other's occurrence, so the weekly full scrub would silently never run.</summary>
    [Fact]
    public async Task The_two_scrub_entries_keep_their_own_baselines()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = new List<EnqueueJob>();
        var settings = new FakePspsSettings();
        settings.Current.Integrity.MetadataScrubSchedule = "*/10 * * * *";
        settings.Current.Integrity.FullScrubSchedule = "*/15 * * * *";

        // The enqueue is a plain delegate rather than the job table, so the singleton rule does not hide the
        // second claim: what is under test is the scheduler's own state.
        var scheduler = new SchedulerService(
            (request, _) =>
            {
                enqueued.Add(request);
                return Task.CompletedTask;
            },
            settings,
            new FakeSchedulerBaselineStore(),
            new CapturingLogger<SchedulerService>());

        await scheduler.RunOnceAsync(Start, ct);

        // 00:15:01 is past BOTH the metadata entry's :10 and the full entry's :15.
        await scheduler.RunOnceAsync(Start.AddMinutes(15).AddSeconds(1), ct);

        enqueued.Where(job => job.Kind == JobKinds.Scrub).Select(job => ((ScrubParams)job.Params).Level)
            .Should().BeEquivalentTo([ScrubLevels.Metadata, ScrubLevels.Full]);
    }

    [Fact]
    public async Task The_index_snapshot_entry_follows_index_snapshotSchedule()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;

        // The default "0 3 * * *".
        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddHours(2), ct);
        (await fixture.CountAsync(JobKinds.IndexSnapshot, ct)).Should().Be(0);

        await fixture.Scheduler.RunOnceAsync(Start.AddHours(3).AddMinutes(1), ct);
        (await fixture.CountAsync(JobKinds.IndexSnapshot, ct)).Should().Be(1);
    }

    [Fact]
    public async Task An_index_snapshot_that_is_already_active_drops_the_occurrence()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Index.SnapshotSchedule = "* * * * *";

        await fixture.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), ct);

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(1).AddSeconds(1), ct);

        (await fixture.CountAsync(JobKinds.IndexSnapshot, ct)).Should().Be(1, "index-snapshot is a singleton kind");
    }

    [Fact]
    public async Task A_scrub_that_is_already_active_drops_the_occurrence()
    {
        var fixture = NewFixture();
        var ct = TestContext.Current.CancellationToken;
        fixture.Settings.Current.Integrity.MetadataScrubSchedule = "* * * * *";

        await fixture.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Scrub, new ScrubParams(ScrubLevels.Full, null, null), [], []), ct);

        await fixture.Scheduler.RunOnceAsync(Start, ct);
        await fixture.Scheduler.RunOnceAsync(Start.AddMinutes(1).AddSeconds(1), ct);

        (await fixture.CountAsync(JobKinds.Scrub, ct)).Should().Be(1, "scrub is a singleton kind");
    }

    private static Fixture NewFixture()
    {
        var index = new InMemoryIndex();
        var settings = new FakePspsSettings();
        var jobs = new JobService(index, new FakeClock(), new JobSignal(), new CurrentJob());
        var log = new CapturingLogger<SchedulerService>();
        var scheduler = new SchedulerService(
            (request, ct) => jobs.EnqueueAsync(request, ct), settings, new FakeSchedulerBaselineStore(), log);
        return new Fixture(index, settings, jobs, log, scheduler);
    }

    private sealed record Fixture(
        InMemoryIndex Index,
        FakePspsSettings Settings,
        JobService Jobs,
        CapturingLogger<SchedulerService> Log,
        SchedulerService Scheduler)
    {
        public async Task<int> CountAsync(string kind, CancellationToken ct) =>
            (await ((IJobRepository)Index).ListAsync(null, kind, null, 100, ct)).Items.Count;

        /// <summary>The parameters of every <c>scrub</c> row, read back off the job table the way the
        /// dispatcher will read them.</summary>
        public async Task<IReadOnlyList<ScrubParams>> ScrubParamsAsync(CancellationToken ct) =>
            [.. (await ((IJobRepository)Index).ListAsync(null, JobKinds.Scrub, null, 100, ct)).Items
                .Select(job => JsonSerializer.Deserialize<ScrubParams>(job.ParamsJson)!)];

        /// <summary>Marks every active job succeeded, so the singleton gate stops suppressing the next
        /// occurrence — the dispatcher's job in the server, done by hand here.</summary>
        public async Task FinishAsync(CancellationToken ct)
        {
            var repository = (IJobRepository)Index;
            foreach (var job in await repository.ListActiveAsync(ct))
            {
                job.Status = JobStatus.Succeeded;
                await repository.UpdateAsync(job, ct);
            }
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
