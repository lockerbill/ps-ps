using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>index-snapshot</c> job (FS §11, DS §8.8, §8.9): the job-shaped wrapper around
/// <see cref="IndexSnapshotService"/>. What it owns is the REPORT — the name an operator has to know to
/// restore from — and the singleton rule that stops two snapshots of the same index fighting each other.</summary>
public sealed class IndexSnapshotJobTests
{
    private const string AProvider = "fake";
    private const string BProvider = "fake-b";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness() =>
        new(new FakeAdapterFactory(AProvider), new FakeAdapterFactory(BProvider));

    private static Task<Job> EnqueueAsync(ServiceTestHarness harness) =>
        harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), Ct);

    private static IndexSnapshotResult ResultOf(Job job) =>
        JsonSerializer.Deserialize<IndexSnapshotResult>(job.ResultJson!)!;

    [Fact]
    public async Task The_job_succeeds_and_reports_what_it_wrote_and_where()
    {
        var harness = NewHarness();
        var backup = harness.AddPartition("backup", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);
        harness.AddPartition("plain", provider: BProvider);

        var job = await harness.RunJobToCompletionAsync((await EnqueueAsync(harness)).Id, Ct);

        job.Status.Should().Be(JobStatus.Succeeded, job.Error);
        var result = ResultOf(job);
        result.Name.Should().Be(IndexPaths.SnapshotName(harness.Clock.UtcNow));
        result.PartitionIds.Should().Equal([backup.Id]);
        result.Size.Should().BeGreaterThan(0);
        result.Deleted.Should().Be(0);
        harness.AdapterFor(backup).Objects.Keys.Should().Contain(IndexPaths.Snapshot(result.Name).Value);
    }

    [Fact]
    public async Task The_job_fails_when_the_snapshot_reached_no_partition_at_all()
    {
        var harness = NewHarness();
        harness.AddPartition("off", provider: AProvider, state: PartitionState.Disabled);

        var job = await harness.RunJobToCompletionAsync((await EnqueueAsync(harness)).Id, Ct);

        job.Status.Should().Be(JobStatus.Failed);
        job.Error.Should().NotBeNullOrEmpty();
        job.ResultJson.Should().BeNull("a job that failed reports nothing");
    }

    [Fact]
    public async Task The_job_fails_when_the_index_cannot_be_exported()
    {
        var harness = NewHarness();
        var backup = harness.AddPartition("backup", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);
        harness.Exporter.Throw = new IOException("the disk is full");

        var job = await harness.RunJobToCompletionAsync((await EnqueueAsync(harness)).Id, Ct);

        job.Status.Should().Be(JobStatus.Failed);
        harness.AdapterFor(backup).Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_one_snapshot_may_be_queued_or_running_at_a_time()
    {
        var harness = NewHarness();
        harness.AddPartition("backup", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);
        await EnqueueAsync(harness);

        var act = async () => await EnqueueAsync(harness);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task A_cancel_already_requested_stops_the_snapshot_before_it_writes_anything()
    {
        var harness = NewHarness();
        var backup = harness.AddPartition("backup", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);

        var enqueued = await EnqueueAsync(harness);
        enqueued.CancelRequested = true;
        await ((IJobRepository)harness.Index).UpdateAsync(enqueued, Ct);

        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Cancelled);
        harness.AdapterFor(backup).Objects.Should().BeEmpty("the flag is read at the first partition boundary");
    }

    [Fact]
    public async Task A_cancel_that_lands_mid_upload_stops_the_snapshot_between_partitions()
    {
        var harness = NewHarness();
        var first = harness.AddPartition("backup-1", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);
        var second = harness.AddPartition("backup-2", provider: BProvider, tags: [IndexSnapshotService.BackupTag]);

        var enqueued = await EnqueueAsync(harness);

        // The cancel lands WHILE the first partition is being written — the case a poll at the top of the
        // loop alone would lose, because the checkpoint that follows writes the whole job row and would
        // stamp `cancel_requested` back to false.
        harness.AdapterFor(first).ThrowOn = (operation, _) =>
        {
            if (operation == "put")
            {
                RequestCancel(harness, enqueued.Id);
            }

            return null;
        };

        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Cancelled);
        harness.AdapterFor(first).Objects.Keys.Should()
            .Contain(k => k.StartsWith(IndexPaths.Prefix, StringComparison.Ordinal), "the partition that was mid-upload keeps its copy");
        harness.AdapterFor(second).Objects.Should().BeEmpty("nothing is written after the cancel");
    }

    /// <summary>Sets <c>cancel_requested</c> the way <c>POST /v1/jobs/{id}/cancel</c> does — through the
    /// repository, on a row read fresh — from inside an adapter callback, which is synchronous. The index
    /// here is in memory, so blocking on it cannot deadlock.</summary>
    private static void RequestCancel(ServiceTestHarness harness, string jobId)
    {
        var jobs = (IJobRepository)harness.Index;
        var row = jobs.GetByIdAsync(jobId, CancellationToken.None).GetAwaiter().GetResult()!;
        row.CancelRequested = true;
        jobs.UpdateAsync(row, CancellationToken.None).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task The_job_declares_no_partitions_so_it_never_waits_on_other_work()
    {
        var harness = NewHarness();
        harness.AddPartition("backup", provider: AProvider, tags: [IndexSnapshotService.BackupTag]);

        var job = await EnqueueAsync(harness);

        job.PartitionIdsJson.Should().Be("[]");
        job.LockedPrefixesJson.Should().Be("[]");
    }
}
