using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>rescan</c> job and the two ways one is started (FS §4.2, §4.4, §11): on demand through
/// <see cref="PartitionService.RescanAsync"/>, and by itself when a partition is added over a root that
/// already holds files.
///
/// <para>The refusal rule is the interesting half. A rescan rewrites index rows all over a partition, so it
/// must not run beside a job that is in the middle of rewriting paths on the same partition — but a job that
/// holds NO path locks (a scrub) only reads, and holding a rescan back for it would mean an operator can
/// never reconcile a partition while the weekly sweep is running.</para></summary>
public sealed class RescanJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── the handler ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_job_runs_the_rescan_and_publishes_its_report()
    {
        using var harness = new ServiceTestHarness();
        var adapter = new InMemoryAdapter();
        var partition = harness.AddPartition("a", adapter);
        await PutAsync(adapter, "vol/a.txt", "one");
        await PutAsync(adapter, "vol/b.txt", "two");

        var enqueued = await harness.Partitions.RescanAsync("a", adoptMissingAsDeleted: false, Ct);
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        job.ResultJson.Should().NotBeNull();
        JsonDocument.Parse(job.ResultJson!).RootElement.GetProperty("imported").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task A_cancel_stops_the_walk_between_objects()
    {
        using var harness = new ServiceTestHarness();
        var adapter = new InMemoryAdapter();
        var partition = harness.AddPartition("a", adapter);
        await PutAsync(adapter, "vol/a.txt", "one");
        await PutAsync(adapter, "vol/b.txt", "two");

        var parameters = new RescanParams(partition.Id, false);
        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Rescan, parameters, [partition.Id], []), Ct);
        await harness.Jobs.CancelAsync(job.Id, Ct);
        job = await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, Ct) ?? throw new InvalidOperationException();

        // Queued jobs are cancelled outright, so put it back where a running one would be.
        job.Status = JobStatus.Running;
        await ((IJobRepository)harness.Index).UpdateAsync(job, Ct);

        var act = () => harness.Rescan.RunAsync(new JobContext(job, harness.Index, harness.Clock), parameters, Ct);

        await act.Should().ThrowAsync<OperationCanceledException>();

        // It stopped ON an object boundary: the first was reconciled, the second never looked at.
        var checkpoint = JsonSerializer.Deserialize<RescanCheckpoint>(job.CheckpointJson!)!;
        checkpoint.SoFar.Imported.Should().Be(1);
        (await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/b.txt"), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task A_resumed_rescan_starts_over_without_counting_anything_twice()
    {
        using var harness = new ServiceTestHarness();
        var adapter = new InMemoryAdapter();
        var partition = harness.AddPartition("a", adapter);
        await PutAsync(adapter, "vol/a.txt", "one");
        await PutAsync(adapter, "vol/b.txt", "two");

        var parameters = new RescanParams(partition.Id, false);

        // The pre-crash attempt.
        var first = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Rescan, parameters, [partition.Id], []), Ct);
        var firstReport = await harness.Rescan.RunAsync(new JobContext(first, harness.Index, harness.Clock), parameters, Ct);
        firstReport.Imported.Should().Be(2);

        // What startup recovery hands back: the same row, re-queued, with its checkpoint intact.
        var resumed = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Rescan, parameters, [partition.Id], []), Ct);
        resumed.CheckpointJson = JsonSerializer.Serialize(new RescanCheckpoint(harness.Clock.UtcNow, "vol/a.txt", firstReport));
        await ((IJobRepository)harness.Index).UpdateAsync(resumed, Ct);

        var report = await harness.Rescan.RunAsync(new JobContext(resumed, harness.Index, harness.Clock), parameters, Ct);

        report.Imported.Should().Be(0, "the walk starts over and the first attempt's imports are now matches");
        report.Matched.Should().Be(2);
        report.Missing.Should().Be(0);
    }

    // ── starting one ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rescanning_declares_the_partition_it_reads()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("a", new InMemoryAdapter());

        var job = await harness.Partitions.RescanAsync("a", adoptMissingAsDeleted: true, Ct);

        job.Kind.Should().Be(JobKinds.Rescan);
        JobService.PartitionIdsOf(job).Should().Equal(partition.Id);
        JobService.LockedPrefixesOf(job).Should().BeEmpty("a rescan rewrites index rows, not paths");
        JsonSerializer.Deserialize<RescanParams>(job.ParamsJson)!.AdoptMissingAsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task Rescanning_a_partition_that_does_not_exist_is_a_not_found()
    {
        using var harness = new ServiceTestHarness();

        var act = () => harness.Partitions.RescanAsync("nope", false, Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Theory]
    [InlineData(JobKinds.FolderMove)]
    [InlineData(JobKinds.Migrate)]
    public async Task A_job_holding_path_locks_on_the_partition_refuses_the_rescan(string kind)
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("a", new InMemoryAdapter());

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(kind, new object(), [partition.Id], [VirtualPath.Parse("/vol/work")]), Ct);

        var act = () => harness.Partitions.RescanAsync("a", false, Ct);

        (await act.Should().ThrowAsync<JobConflictException>()).Which.Message.Should().Contain(kind);
    }

    [Fact]
    public async Task A_lock_free_job_on_the_partition_does_not_hold_a_rescan_back()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("a", new InMemoryAdapter());

        await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Scrub, new object(), [partition.Id], []), Ct);

        var job = await harness.Partitions.RescanAsync("a", false, Ct);

        job.Kind.Should().Be(JobKinds.Rescan);
    }

    /// <summary>A drain declares only its SOURCE partition and holds no path locks, so nothing above would
    /// stop a rescan of the drain's target — and that rescan would meet the object between the migrator's
    /// MoveAsync and its compare-and-swap commit, judge it an import conflict, and move it into a trash slot
    /// under the commit's feet. `drain` and `rescan` are therefore mutually exclusive kinds, whatever
    /// partition each one names.</summary>
    [Theory]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.Running)]
    public async Task An_active_drain_anywhere_refuses_a_rescan(string status)
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake-b"));
        harness.AddPartition("a", new InMemoryAdapter());
        var draining = harness.AddPartition("b", new InMemoryAdapter(), provider: "fake-b");

        var drain = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Drain, new object(), [draining.Id], []), Ct);
        if (status == JobStatus.Running)
        {
            harness.Index.Jobs[drain.Id].Status = JobStatus.Running;
        }

        var act = () => harness.Partitions.RescanAsync("a", false, Ct);

        (await act.Should().ThrowAsync<JobConflictException>())
            .Which.Message.Should().Contain(JobKinds.Drain);
    }

    [Fact]
    public async Task A_locking_job_on_another_partition_is_none_of_this_rescans_business()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake-b"));
        harness.AddPartition("a", new InMemoryAdapter());
        var other = harness.AddPartition("b", new InMemoryAdapter(), provider: "fake-b");

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new object(), [other.Id], [VirtualPath.Parse("/vol/work")]), Ct);

        (await harness.Partitions.RescanAsync("a", false, Ct)).Kind.Should().Be(JobKinds.Rescan);
    }

    // ── the initial rescan on add ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Adding_a_partition_over_a_root_that_already_holds_files_enqueues_a_rescan()
    {
        using var harness = new ServiceTestHarness();
        var adapter = (InMemoryAdapter)harness.Factories[0].Adapter;
        await PutAsync(adapter, "vol/already-here.txt", "content nobody told the index about");

        var partition = await harness.Partitions.AddAsync(NewCreate("a"), Ct);

        var jobs = await harness.Jobs.ListAsync(null, JobKinds.Rescan, null, 10, Ct);
        var job = jobs.Items.Should().ContainSingle().Subject;
        JobService.PartitionIdsOf(job).Should().Equal(partition.Id);
    }

    [Fact]
    public async Task Adding_a_partition_over_an_empty_root_starts_nothing()
    {
        using var harness = new ServiceTestHarness();

        await harness.Partitions.AddAsync(NewCreate("a"), Ct);

        (await harness.Jobs.ListAsync(null, JobKinds.Rescan, null, 10, Ct)).Items.Should().BeEmpty();
    }

    /// <summary>The other half of the drain↔rescan exclusion, carried out of M8: <see cref="PartitionService.RescanAsync"/>
    /// refuses an on-demand rescan while a drain is active, but the INITIAL rescan is enqueued by
    /// <see cref="PartitionService.AddAsync"/>, which never went through that check — so a partition added
    /// mid-drain could be both a drain target (placement picks it the moment it is active) and under rescan.
    /// The add itself must keep working, so the rescan is skipped with a Warning and the operator runs
    /// <c>psps partition rescan</c> once the drain is over (FS §4.4).</summary>
    [Theory]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.Running)]
    public async Task An_active_drain_holds_back_the_initial_rescan_and_says_so(string status)
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake-b"));
        var draining = harness.AddPartition("b", new InMemoryAdapter(), provider: "fake-b");

        var drain = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Drain, new object(), [draining.Id], []), Ct);
        if (status == JobStatus.Running)
        {
            harness.Index.Jobs[drain.Id].Status = JobStatus.Running;
        }

        var adapter = (InMemoryAdapter)harness.Factories[0].Adapter;
        await PutAsync(adapter, "vol/already-here.txt", "content nobody told the index about");

        var partition = await harness.Partitions.AddAsync(NewCreate("a"), Ct);

        partition.State.Should().Be(PartitionState.Active, "the add itself is never refused over a drain");
        (await harness.Jobs.ListAsync(null, JobKinds.Rescan, null, 10, Ct)).Items
            .Should().BeEmpty("a rescan started here would walk a partition the drain can be writing onto");

        harness.PartitionLog.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains(partition.Id, StringComparison.Ordinal)
            && e.Message.Contains(drain.Id, StringComparison.Ordinal));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static PartitionCreate NewCreate(string name) =>
        new(name, "fake", null, new JsonObject { ["path"] = "/mnt/x" }, null, null);

    private static Task PutAsync(InMemoryAdapter adapter, string path, string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        return adapter.PutAsync(ProviderPath.Parse(path), new MemoryStream(data), data.Length, new PutOptions(), Ct);
    }
}
