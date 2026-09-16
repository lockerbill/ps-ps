using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Placement;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>drain</c> job (FS §4.2, §9): every blob off the partition through
/// <see cref="BlobMigrator"/>, targets re-chosen per blob by the placement rules with the source excluded,
/// trash slots included. It stops between blobs — for a cancel, for a crash, and for an operator who takes
/// the partition back out of <c>draining</c> — and it only ever claims <c>drained</c> when the partition is
/// really empty.</summary>
public sealed class DrainJobTests
{
    private const string SourceProvider = "fake";
    private const string BProvider = "fake-b";
    private const string CProvider = "fake-c";
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness()
    {
        var harness = new ServiceTestHarness(
            new FakeAdapterFactory(SourceProvider), new FakeAdapterFactory(BProvider), new FakeAdapterFactory(CProvider));
        harness.EnableDedup();
        return harness;
    }

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static Task<Job> StartDrainAsync(ServiceTestHarness harness) =>
        DrainJobAsync(harness);

    private static async Task<Job> DrainJobAsync(ServiceTestHarness harness)
    {
        var update = await harness.Partitions.UpdateAsync("A", new PartitionPatch(State: PartitionState.Draining), Ct);
        return update.DrainJob!;
    }

    private static DrainResult ResultOf(Job job) =>
        JsonSerializer.Deserialize<DrainResult>(job.ResultJson!)!;

    private static DrainCheckpoint CheckpointOf(Job job) =>
        JsonSerializer.Deserialize<DrainCheckpoint>(job.CheckpointJson!)!;

    private static Task<NodeInfo> StatAsync(ServiceTestHarness harness, string path) =>
        harness.Namespace.StatAsync(VirtualPath.Parse(path), Ct);

    private static async Task<byte[]> ReadAsync(ServiceTestHarness harness, string path)
    {
        await using var download = await harness.Download.OpenAsync(VirtualPath.Parse(path), null, Ct);
        using var buffer = new MemoryStream();
        await download.Content.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    /// <summary>The whole job, over the six shapes a blob can have: plain files, a rules-bound one, a
    /// deduplicated one with two references, a trashed holder in its slot, and one big enough to go in
    /// ordered parts.</summary>
    [Fact]
    public async Task A_drain_moves_every_blob_including_the_trashed_one_and_marks_the_partition_drained()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 64 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 64 * MiB);
        var c = harness.AddPartition("C", provider: CProvider, capacityBytes: 64 * MiB);

        await harness.Rules.ReplaceAsync(
            [
                new PlacementRule(
                    "",
                    0,
                    "photos to C",
                    Enabled: true,
                    new RuleMatch(null, "/vol/photos/**", null, null, null),
                    [new RuleTarget("C", null)],
                    RuleFallback.Fail),
            ],
            Ct);

        var one = Payload(1024, 1);
        var two = Payload(2048, 2);
        var photo = Payload(4096, 3);
        var shared = Payload(8192, 4);
        var deleted = Payload(512, 5);
        var big = Payload((int)(10 * MiB), 6);

        await TestSupport.UploadAsync(harness, "/vol/one.bin", one, partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/two.bin", two, partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/photos/p.bin", photo, partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/dup.bin", shared, partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/dup-2.bin", shared, partitionOverride: "A");
        var gone = (await TestSupport.UploadAsync(harness, "/vol/gone.bin", deleted, partitionOverride: "A")).Node.Node;
        await TestSupport.UploadAsync(harness, "/vol/big.bin", big, partitionOverride: "A");
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.bin"), false, false, Ct);

        (await StatAsync(harness, "/vol/dup.bin")).Node.Should().NotBeNull();
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(6, "six blobs, one of them shared by two nodes");

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);
        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);

        // 1. The partition is empty, says so, and is still draining — the drain does not put it back.
        var drained = harness.Index.Partitions[a.Id];
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
        drained.UsedBytes.Should().Be(0);
        drained.Drained.Should().BeTrue();
        drained.State.Should().Be(PartitionState.Draining);
        harness.AdapterFor(a).Objects.Should().BeEmpty("every object left with its blob");

        // 2. Every live node still resolves, and reads the bytes it always had, from B or C.
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/vol/one.bin"] = one,
            ["/vol/two.bin"] = two,
            ["/vol/photos/p.bin"] = photo,
            ["/vol/dup.bin"] = shared,
            ["/vol/dup-2.bin"] = shared,
            ["/vol/big.bin"] = big,
        };

        foreach (var (path, content) in expected)
        {
            var info = await StatAsync(harness, path);
            info.Partition!.Name.Should().BeOneOf("B", "C");
            (await ReadAsync(harness, path)).Should().Equal(content, "'{0}' still reads its own bytes", path);
        }

        // 3. The rules applied to the move exactly as they would to an upload, with A excluded.
        (await StatAsync(harness, "/vol/photos/p.bin")).Partition!.Id.Should().Be(c.Id);

        // 4. The trashed holder took its slot and its sidecar with it, and still lists as trash.
        var trashedNow = (await ((INodeRepository)harness.Index).GetByIdAsync(gone.Id, Ct))!;
        var slotPartition = harness.Index.Partitions[harness.Index.Blobs[trashedNow.BlobId!].PartitionId];
        var slotAdapter = harness.AdapterFor(slotPartition);
        slotAdapter.Objects.Should().ContainKey($".psps-trash/{gone.Id}/gone.bin");
        slotAdapter.Objects[$".psps-trash/{gone.Id}/gone.bin"].Should().Equal(deleted);
        slotAdapter.Objects.Should().ContainKey($".psps-trash/{gone.Id}/.psps-meta.json");

        var entry = (await harness.Trash.ListAsync(new TrashListOptions(), Ct)).Items.Single(e => e.Node.Id == gone.Id);
        entry.Partition!.Name.Should().Be(slotPartition.Name, "the trash listing names where the object is NOW");

        // 5. The report.
        var result = ResultOf(finished);
        result.Migrated.Should().Be(6);
        result.Bytes.Should().Be(one.Length + two.Length + photo.Length + shared.Length + deleted.Length + big.Length);
        result.Passes.Should().Be(1);
    }

    [Fact]
    public async Task A_cancel_stops_the_drain_between_blobs_and_leaves_the_rest_where_they_are()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        for (var i = 0; i < 4; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/c{i}.bin", Payload(1024 + i, 10 + i), partitionOverride: "A");
        }

        var job = await StartDrainAsync(harness);

        var puts = 0;
        harness.AdapterFor(b).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "put", StringComparison.Ordinal) && ++puts == 2)
            {
                harness.Jobs.CancelAsync(job.Id, CancellationToken.None).GetAwaiter().GetResult();
            }

            return null;
        };

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Cancelled);
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(2, "the two blobs whose turn had not come are untouched");
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(b.Id, Ct)).Should().Be(2);
        harness.AdapterFor(b).Objects.Keys.Where(k => k.StartsWith("vol/", StringComparison.Ordinal)).Should().HaveCount(2);

        harness.Index.Partitions[a.Id].Drained.Should().BeFalse("a partition the drain did not empty is not drained");
        harness.Index.Partitions[a.Id].State.Should().Be(PartitionState.Draining);
    }

    /// <summary>A crash mid-blob: the checkpoint names the last blob FINISHED, so the one that was in flight
    /// is walked again on the next attempt (nothing of it committed, so its compare-and-swap still matches and
    /// its temporary carries a ulid of its own). The blobs before it are not re-counted.</summary>
    [Fact]
    public async Task A_run_resumed_after_a_crash_carries_on_after_the_last_finished_blob()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        for (var i = 0; i < 6; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/r{i}.bin", Payload(2048 + i, 30 + i), partitionOverride: "A");
        }

        var job = await StartDrainAsync(harness);

        var puts = 0;
        using var host = new CancellationTokenSource();
        harness.AdapterFor(b).ThrowOn = (op, _) =>
        {
            if (!string.Equals(op, "put", StringComparison.Ordinal) || ++puts != 3)
            {
                return null;
            }

            host.Cancel();
            return new OperationCanceledException(host.Token);
        };

        await harness.Dispatcher.RunOnceAsync(host.Token);
        await harness.Dispatcher.DrainAsync();

        var crashed = (await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, Ct))!;
        crashed.Status.Should().Be(JobStatus.Running, "a job stopped by shutdown stays running for recovery");
        CheckpointOf(crashed).Done.Should().Be(2);

        // The process came back.
        harness.AdapterFor(b).ThrowOn = null;
        await harness.Dispatcher.RecoverAfterRestartAsync(Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Migrated.Should().Be(6, "the two blobs the dead attempt finished are not counted twice");
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
        harness.Index.Partitions[a.Id].Drained.Should().BeTrue();
    }

    [Fact]
    public async Task A_blob_nothing_can_take_is_skipped_this_pass_and_fails_the_job_on_the_next()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 8 * 1024);

        await TestSupport.UploadAsync(harness, "/vol/small.bin", Payload(1024, 60), partitionOverride: "A");
        var huge = (await TestSupport.UploadAsync(harness, "/vol/huge.bin", Payload(64 * 1024, 61), partitionOverride: "A")).Node.Blob!;

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Failed);
        finished.Error.Should().Contain("1 blob(s) could not be migrated off 'A'").And.Contain("No partition can accept");
        finished.ResultJson.Should().BeNull();

        CheckpointOf(finished).LastSkipReason.Should().Contain("No partition can accept");

        harness.Index.Blobs[huge.Id].PartitionId.Should().Be(a.Id, "a blob that could not be placed stays where it is");
        harness.Index.Partitions[a.Id].Drained.Should().BeFalse();
    }

    /// <summary>A blob whose row moved under the copy is a conflict the drain SKIPS — it has thousands more
    /// to get on with — and the next pass finds it settled and moves it.</summary>
    [Fact]
    public async Task A_superseded_blob_is_retried_on_the_next_pass()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/plain.bin", Payload(1024, 70), partitionOverride: "A");
        var content = Payload(2048, 71);
        var raced = (await TestSupport.UploadAsync(harness, "/vol/race.bin", content, partitionOverride: "A")).Node.Blob!;
        var other = (await TestSupport.UploadAsync(harness, "/vol/race-2.bin", content, partitionOverride: "A")).Node.Node;

        var interfered = false;
        harness.AdapterFor(harness.Index.Partitions.Values.Single(p => p.Name == "B")).ThrowOn = (op, path) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal)
                && path.Value.EndsWith("race.bin", StringComparison.Ordinal)
                && !interfered)
            {
                interfered = true;
                harness.Index.Blobs[raced.Id].HolderNodeId = other.Id;
            }

            return null;
        };

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        interfered.Should().BeTrue("the test only proves anything if the race really happened");

        var result = ResultOf(finished);
        result.Migrated.Should().Be(2);
        result.Passes.Should().Be(2, "the skipped blob earned the pass that moved it");

        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
        harness.Index.Partitions[a.Id].Drained.Should().BeTrue();
    }

    [Fact]
    public async Task A_partition_taken_out_of_draining_stops_the_job_without_claiming_it_drained()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        for (var i = 0; i < 3; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/s{i}.bin", Payload(1024 + i, 80 + i), partitionOverride: "A");
        }

        var job = await StartDrainAsync(harness);

        var puts = 0;
        harness.AdapterFor(b).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "put", StringComparison.Ordinal) && ++puts == 1)
            {
                // Somebody changed their mind, without going through PartitionService (which would also
                // cancel the job): the drain must notice the STATE, not just the cancel flag.
                harness.Index.Partitions[a.Id].State = PartitionState.Active;
            }

            return null;
        };

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Migrated.Should().Be(1, "it reports what it did move before it was told to stop");
        harness.Index.Partitions[a.Id].Drained.Should().BeFalse();
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(2);
    }
}
