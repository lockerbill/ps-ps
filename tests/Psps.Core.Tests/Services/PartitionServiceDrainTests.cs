using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The <c>draining</c> state as an operation (FS §4.2, §9, task-3-brief.md): a PATCH that sets it is
/// what STARTS the drain, so the state write and the job row are one transaction; leaving the state again is
/// what stops it. Everything the drain job itself does lives in <see cref="Jobs.DrainJobTests"/>.</summary>
public sealed class PartitionServiceDrainTests
{
    private const string SourceProvider = "fake";
    private const string TargetProvider = "fake-target";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness() =>
        new(new FakeAdapterFactory(SourceProvider), new FakeAdapterFactory(TargetProvider));

    private static Task<Page<Job>> DrainJobsAsync(ServiceTestHarness harness, string? status) =>
        ((IJobRepository)harness.Index).ListAsync(status, JobKinds.Drain, null, 50, Ct);

    [Theory]
    [InlineData(PartitionState.Active)]
    [InlineData(PartitionState.ReadOnly)]
    public async Task Setting_draining_enqueues_exactly_one_drain_job_for_that_partition(PartitionState from)
    {
        using var harness = NewHarness();
        var partition = harness.AddPartition("A", state: from, provider: SourceProvider);

        var update = await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);

        update.Partition.State.Should().Be(PartitionState.Draining);
        harness.Index.Partitions[partition.Id].State.Should().Be(PartitionState.Draining);

        var job = update.DrainJob.Should().NotBeNull().And.Subject.As<Job>();
        job.Kind.Should().Be(JobKinds.Drain);
        job.Status.Should().Be(JobStatus.Queued);
        JobService.PartitionIdsOf(job).Should().Equal(partition.Id);
        JobService.LockedPrefixesOf(job).Should().BeEmpty("a drain rewrites no virtual path; the singleton rule is what keeps it alone");

        var stored = await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, Ct);
        stored!.ParamsJson.Should().Contain(partition.Id);
        System.Text.Json.JsonSerializer.Deserialize<DrainParams>(stored.ParamsJson)!.PartitionId.Should().Be(partition.Id);

        (await DrainJobsAsync(harness, null)).Items.Should().ContainSingle();
    }

    [Theory]
    [InlineData(PartitionState.Disabled)]
    [InlineData(PartitionState.Unreachable)]
    public async Task A_partition_that_cannot_be_reached_cannot_be_drained(PartitionState from)
    {
        using var harness = NewHarness();
        var partition = harness.AddPartition("A", state: from, provider: SourceProvider);

        var act = () => harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("drain needs a reachable partition");
        harness.Index.Partitions[partition.Id].State.Should().Be(from);
        (await DrainJobsAsync(harness, null)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_draining_patch_while_the_drain_is_active_is_a_conflict()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);

        await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);
        var act = () => harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);

        await act.Should().ThrowAsync<JobConflictException>();
        (await DrainJobsAsync(harness, null)).Items.Should().ContainSingle("the refused patch left no second job behind");
    }

    /// <summary>The other half of the drain/rescan exclusion (FS §11): a drain writes onto partitions it
    /// never declared — the targets it places blobs on — so it must not start while a rescan of any partition
    /// is walking one of them. The refused patch leaves the partition exactly as it found it.</summary>
    [Theory]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.Running)]
    public async Task Entering_draining_while_a_rescan_is_active_is_a_conflict(string status)
    {
        using var harness = NewHarness();
        var partition = harness.AddPartition("A", provider: SourceProvider);

        var rescan = await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Rescan, new object(), [partition.Id], []), Ct);
        if (status == JobStatus.Running)
        {
            harness.Index.Jobs[rescan.Id].Status = JobStatus.Running;
        }

        var act = () => harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);

        (await act.Should().ThrowAsync<JobConflictException>()).Which.Message.Should().Contain(JobKinds.Rescan);
        harness.Index.Partitions[partition.Id].State.Should().Be(PartitionState.Active, "a refused patch changes nothing");
        (await DrainJobsAsync(harness, null)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Unreachable_is_still_not_a_state_a_client_may_set()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);

        var act = () => harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Unreachable), Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("unreachable");
    }

    [Fact]
    public async Task Leaving_draining_cancels_the_drain_job_and_clears_the_drained_flag()
    {
        using var harness = NewHarness();
        var partition = harness.AddPartition("A", provider: SourceProvider);

        var drain = (await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct)).DrainJob!;
        harness.Index.Partitions[partition.Id].Drained = true;

        var update = await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Active), Ct);

        update.Partition.State.Should().Be(PartitionState.Active);
        update.DrainJob.Should().BeNull();
        harness.Index.Partitions[partition.Id].Drained.Should().BeFalse("a partition that is no longer draining is no longer drained");

        var cancelled = await ((IJobRepository)harness.Index).GetByIdAsync(drain.Id, Ct);
        cancelled!.Status.Should().Be(JobStatus.Cancelled);
    }

    [Fact]
    public async Task Leaving_draining_leaves_another_partitions_drain_alone()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var b = harness.AddPartition("B", provider: TargetProvider);

        var drain = (await harness.Partitions.UpdateAsync("B", new PartitionPatch(State: PartitionState.Draining), Ct)).DrainJob!;

        // A was never draining, so there is nothing of A's to cancel — and B's job is not A's to touch.
        await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.ReadOnly), Ct);

        (await ((IJobRepository)harness.Index).GetByIdAsync(drain.Id, Ct))!.Status.Should().Be(JobStatus.Queued);
        harness.Index.Partitions[b.Id].State.Should().Be(PartitionState.Draining);
    }

    [Fact]
    public async Task Placement_never_chooses_a_draining_partition()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var b = harness.AddPartition("B", provider: TargetProvider);

        await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);

        var decision = await harness.Placement.ChooseAsync(VirtualPath.Parse("/vol/new.bin"), 1024, null, null, Ct);

        decision.Candidates.Select(p => p.Id).Should().Equal(b.Id);
    }

    [Fact]
    public async Task Remove_refuses_while_blobs_remain_and_says_to_drain_first()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        await TestSupport.UploadAsync(harness, "/vol/stay.bin", Payload(512, 1), partitionOverride: "A");

        var act = () => harness.Partitions.RemoveAsync("A", force: false, Ct);

        (await act.Should().ThrowAsync<ConflictException>()).Which.Message.Should()
            .Contain("drain", "the message has to name the way out before it names the hammer")
            .And.Contain("force");
    }

    [Fact]
    public async Task Remove_succeeds_once_the_drain_job_has_emptied_the_partition()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/go.bin", Payload(2048, 2), partitionOverride: "A");

        var drain = (await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct)).DrainJob!;
        var finished = await harness.RunJobToCompletionAsync(drain.Id, Ct);
        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);

        harness.Index.Partitions[a.Id].Drained.Should().BeTrue();
        await harness.Partitions.RemoveAsync("A", force: false, Ct);

        harness.Index.Partitions.Should().NotContainKey(a.Id);
    }

    /// <summary>ADR-0019 is unchanged by the drain: <c>force</c> is about abandoning index entries, and it
    /// neither needs nor consults <c>drained</c>.</summary>
    [Fact]
    public async Task Force_removes_a_partition_that_was_never_drained()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/forced.bin", Payload(256, 3), partitionOverride: "A");

        harness.Index.Partitions[a.Id].Drained.Should().BeFalse();
        await harness.Partitions.RemoveAsync("A", force: true, Ct);

        harness.Index.Partitions.Should().NotContainKey(a.Id);
        harness.Index.Nodes[uploaded.Node.Node.Id].State.Should().Be(NodeState.Missing);
    }

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
