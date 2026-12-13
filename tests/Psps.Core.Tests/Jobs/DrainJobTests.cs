using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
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

        // The reason lives in the job's error, which is what an operator reads. The checkpoint the failure
        // leaves belongs to the NEXT pass — cursor cleared, counters and reason reset — so `jobs requeue`
        // walks the partition again instead of resuming behind its end (FS §16).
        var checkpoint = CheckpointOf(finished);
        checkpoint.LastBlobId.Should().BeNull();
        checkpoint.LastSkipReason.Should().BeNull();
        checkpoint.SkippedThisPass.Should().Be(0);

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

    /// <summary>The window after the LAST blob: the partition is empty, so the job is about to mark it
    /// drained — and a patch lands first. The mark is a compare-and-swap on the state (in one transaction with
    /// its own re-read), so it writes nothing: the partition stays as the patch left it, rather than being
    /// put back to <c>draining</c> with <c>drained: true</c> by a whole-row write of a stale snapshot.</summary>
    [Fact]
    public async Task A_patch_that_lands_after_the_last_blob_is_not_undone_by_the_drained_mark()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/m1.bin", Payload(1024, 90), partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/m2.bin", Payload(2048, 91), partitionOverride: "A");

        var job = await StartDrainAsync(harness);

        // The source delete is the LAST thing a migration does, after its commit — so the second one is the
        // latest moment a patch can land and still be ahead of the drained mark.
        var deletes = 0;
        harness.AdapterFor(a).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "delete", StringComparison.Ordinal) && ++deletes == 2)
            {
                harness.Index.Partitions[a.Id].State = PartitionState.Active;
                harness.Index.Partitions[a.Id].Priority = 42;
            }

            return null;
        };

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);

        var stored = harness.Index.Partitions[a.Id];
        stored.State.Should().Be(PartitionState.Active, "the patch is what the operator asked for; the mark must not put it back");
        stored.Drained.Should().BeFalse("a partition that is active again was not left drained by this job");
        stored.Priority.Should().Be(42, "nor may the mark write back a snapshot that predates the patch");
    }

    [Fact]
    public async Task A_blob_whose_holder_node_has_gone_is_skipped_and_named_rather_than_aborting_the_drain()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        var orphan = (await TestSupport.UploadAsync(harness, "/vol/orphan.bin", Payload(1024, 95), partitionOverride: "A")).Node.Blob!;
        await TestSupport.UploadAsync(harness, "/vol/fine.bin", Payload(2048, 96), partitionOverride: "A");

        // The index no longer says where this blob belongs.
        harness.Index.Blobs[orphan.Id].HolderNodeId = "n_01GONEGONEGONEGONEGONEGON";

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Failed, "the damaged row is still there after a pass that could not move it");
        finished.Error.Should().Contain("1 blob(s) could not be migrated off 'A'").And.Contain(orphan.Id);

        harness.Index.Blobs.Values.Count(b => string.Equals(b.PartitionId, a.Id, StringComparison.Ordinal))
            .Should().Be(1, "the healthy blob moved; only the damaged one stayed");
        harness.Index.Partitions[a.Id].Drained.Should().BeFalse();
    }

    /// <summary>A trash entry whose <c>originalPath</c> will not parse cannot be migrated at all — the slot's
    /// own object name is derived from it (<c>BlobService.NameOf</c>) — but it must not take the rest of the
    /// partition down with it: it is skipped, named, and the healthy blobs still move.</summary>
    [Fact]
    public async Task A_trash_entry_with_an_unreadable_original_path_is_skipped_and_named()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        var broken = (await TestSupport.UploadAsync(harness, "/vol/broken.bin", Payload(1500, 97), partitionOverride: "A")).Node;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/broken.bin"), false, false, Ct);
        await TestSupport.UploadAsync(harness, "/vol/healthy.bin", Payload(900, 98), partitionOverride: "A");

        harness.Index.Nodes[broken.Node.Id].TrashOriginalPath = "not a virtual path";

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Failed, "the damaged row is still there after a pass that could not move it");
        finished.Error.Should().Contain("1 blob(s) could not be migrated off 'A'").And.Contain(broken.Blob!.Id);
        CheckpointOf(finished).LastBlobId.Should().BeNull("the failed pass leaves a fresh one for a requeue");

        harness.AdapterFor(b).Objects.Should().ContainKey("vol/healthy.bin", "the healthy blob still moved");
        harness.Index.Blobs[broken.Blob.Id].PartitionId.Should().Be(a.Id);
        harness.Index.Partitions[a.Id].Drained.Should().BeFalse();
    }

    /// <summary>A pass that moved something earns another one, however many have already run. Six blobs that
    /// only ever let one through per pass take six passes, and the drain finishes all six — a fixed cap of
    /// five would have failed a job that was making steady progress.</summary>
    [Fact]
    public async Task A_drain_that_keeps_making_progress_is_never_failed_by_the_number_of_passes()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        const int Blobs = 6;
        for (var i = 0; i < Blobs; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/p{i}.bin", Payload(1024 + i, 100 + i), partitionOverride: "A");
        }

        // Only the FIRST put of each pass may land; the rest are refused for want of room, which is a skip.
        // A pass boundary is visible from here because the walk is in blob-id order, so it restarts at an
        // index no higher than the one the previous pass ended on.
        var previous = -1;
        harness.AdapterFor(b).ThrowOn = (op, path) =>
        {
            if (!string.Equals(op, "put", StringComparison.Ordinal))
            {
                return null;
            }

            // The temporary is `<parent>/.psps-upload-<ulid>-p<i>.bin`, so the digit is five from the end.
            var index = path.Value[^5] - '0';
            var firstOfPass = previous < 0 || index <= previous;
            previous = index;

            return firstOfPass ? null : new InsufficientStorageException("No partition can accept it yet.");
        };

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);

        var result = ResultOf(finished);
        result.Migrated.Should().Be(Blobs);
        result.Passes.Should().Be(Blobs, "one blob per pass, and no cap cut the job short");

        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
        harness.Index.Partitions[a.Id].Drained.Should().BeTrue();
    }

    /// <summary>FS §16: a re-queued job "resumes from its checkpoint, skips what it already did, and
    /// completes". A pass that moved nothing fails AFTER its last per-blob checkpoint, so the checkpoint it
    /// leaves must open a fresh pass — cursor cleared, this-pass counters reset — or the resumed run streams
    /// from the last blob, finds nothing behind it, and fails again on the stale reason without touching a
    /// blob, however much room the operator has freed in the meantime.</summary>
    [Fact]
    public async Task A_failed_drain_that_is_requeued_walks_again_and_finishes_once_there_is_room()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/only.bin", Payload(2048, 41), partitionOverride: "A");

        var full = true;
        harness.AdapterFor(b).ThrowOn = (op, _) =>
            full && string.Equals(op, "put", StringComparison.Ordinal)
                ? new InsufficientStorageException("No partition can accept it yet.")
                : null;

        var job = await StartDrainAsync(harness);
        var failed = await harness.RunJobToCompletionAsync(job.Id, Ct);

        failed.Status.Should().Be(JobStatus.Failed);
        var checkpoint = CheckpointOf(failed);
        checkpoint.LastBlobId.Should().BeNull("the failed pass leaves a fresh one for the requeue to walk");
        checkpoint.SkippedThisPass.Should().Be(0);
        checkpoint.LastSkipReason.Should().BeNull();

        // The operator makes room and re-queues.
        full = false;
        (await harness.Jobs.RequeueAsync(job.Id, Ct)).Status.Should().Be(JobStatus.Queued);

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Migrated.Should().Be(1);
        harness.AdapterFor(b).Objects.Should().ContainKey("vol/only.bin");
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

    /// <summary>M12 (ADR-0031): the migrator refuses to land a live holder beside a case sibling on a
    /// case-insensitive target, before any byte moves. For a drain that is one unmovable blob, not a reason to
    /// abandon the rest: it is skipped and named, and an operator resolves it.</summary>
    [Fact]
    public async Task A_blob_whose_target_holds_a_case_sibling_is_skipped_and_copies_nothing()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: SourceProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);

        await TestSupport.UploadAsync(harness, "/vol/x/Report.txt", Payload(700, 120), partitionOverride: "B");
        var colliding = (await TestSupport.UploadAsync(harness, "/vol/x/report.txt", Payload(800, 121), partitionOverride: "A")).Node.Blob!;
        await TestSupport.UploadAsync(harness, "/vol/x/other.bin", Payload(900, 122), partitionOverride: "A");
        var target = harness.AdapterFor(b);
        var callsBefore = target.Calls.Count;

        var job = await StartDrainAsync(harness);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Failed, "the colliding blob is still on the partition after a pass that could not move it");
        finished.Error.Should().Contain("1 blob(s) could not be migrated off 'A'").And.Contain($"blob {colliding.Id}:");
        target.Calls.Skip(callsBefore)
            .Should().NotContain(c => c.StartsWith("put ", StringComparison.Ordinal) && c.EndsWith("report.txt", StringComparison.Ordinal),
                "the refusal comes before any byte is copied");
        target.Objects.Should().ContainKey("vol/x/other.bin", "the other blob still moved");
        target.Objects.Should().NotContainKey("vol/x/report.txt");
        harness.Index.Blobs[colliding.Id].PartitionId.Should().Be(a.Id);
    }
}
