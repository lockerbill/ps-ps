using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Services.Rebalance;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>rebalance</c> job (FS §9, DS §8.6): it executes a stored plan's moves in order through
/// <see cref="Psps.Core.Services.BlobMigrator"/> — the one cross-partition mover — checkpointing
/// <c>movesDone</c> between them. A plan is an hour old by the time it runs, so a move that no longer applies
/// (the blob went somewhere else, vanished, or the target filled up) is SKIPPED and counted, never a reason to
/// abandon the rest of the plan.</summary>
public sealed class RebalanceJobTests
{
    private const string AProvider = "fake";
    private const string BProvider = "fake-b";
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness()
    {
        var harness = new ServiceTestHarness(new FakeAdapterFactory(AProvider), new FakeAdapterFactory(BProvider));
        harness.EnableDedup();
        return harness;
    }

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static RebalanceResult ResultOf(Job job) => JsonSerializer.Deserialize<RebalanceResult>(job.ResultJson!)!;

    private static RebalanceCheckpoint CheckpointOf(Job job) => JsonSerializer.Deserialize<RebalanceCheckpoint>(job.CheckpointJson!)!;

    /// <summary>Stores a plan of the given moves and enqueues the job that applies it, the way
    /// <c>RebalanceService.ApplyAsync</c> does.</summary>
    private static async Task<Job> ApplyAsync(ServiceTestHarness harness, params RebalanceMove[] moves)
    {
        var plan = new RebalancePlan
        {
            Id = "rp_test",
            Mode = RebalanceModes.Even,
            MovesJson = JsonSerializer.Serialize(moves),
            CreatedAt = harness.Clock.UtcNow,
            ExpiresAt = harness.Clock.UtcNow.AddHours(1),
        };

        await ((IRebalancePlanRepository)harness.Index).AddAsync(plan, Ct);

        var partitionIds = moves.Select(m => m.From).Concat(moves.Select(m => m.To)).Distinct(StringComparer.Ordinal).ToList();
        return await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Rebalance, new RebalanceParams(plan.Id), partitionIds, []), Ct);
    }

    /// <summary>Seeds <paramref name="count"/> files on A and returns the moves that would take them to B.</summary>
    private static async Task<List<RebalanceMove>> SeedMovesAsync(
        ServiceTestHarness harness,
        Partition from,
        Partition to,
        int count,
        int size = 2048)
    {
        var moves = new List<RebalanceMove>();
        for (var i = 0; i < count; i++)
        {
            var outcome = await TestSupport.UploadAsync(harness, $"/vol/m{i}.bin", Payload(size + i, 40 + i), partitionOverride: from.Name);
            moves.Add(new RebalanceMove(outcome.Node.Blob!.Id, from.Id, to.Id, outcome.Node.Blob!.Size));
        }

        return moves;
    }

    [Fact]
    public async Task It_executes_every_move_in_order_and_reports_what_moved()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var moves = await SeedMovesAsync(harness, a, b, 3);

        var job = await ApplyAsync(harness, [.. moves]);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Should().Be(new RebalanceResult(3, 0, moves.Sum(m => m.Size)));
        CheckpointOf(finished).MovesDone.Should().Be(3);

        foreach (var move in moves)
        {
            (await ((IBlobRepository)harness.Index).GetByIdAsync(move.BlobId, Ct))!.PartitionId.Should().Be(b.Id);
        }

        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_blob_that_has_already_moved_or_vanished_is_skipped_not_failed()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var moves = await SeedMovesAsync(harness, a, b, 2);

        // One blob is somewhere else by the time the plan runs; the other is not there at all.
        var elsewhere = harness.Index.Blobs[moves[0].BlobId];
        elsewhere.PartitionId = b.Id;
        var job = await ApplyAsync(harness, moves[0], moves[1], new RebalanceMove("b_ghost", a.Id, b.Id, 100));

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        var result = ResultOf(finished);
        result.Moved.Should().Be(1);
        result.Skipped.Should().Be(2);
        result.Bytes.Should().Be(moves[1].Size);
    }

    [Fact]
    public async Task A_move_the_target_has_no_room_for_is_skipped_with_the_reason_in_the_log()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var tiny = harness.AddPartition("B", provider: BProvider, capacityBytes: 1024);
        var moves = await SeedMovesAsync(harness, a, tiny, 1, size: 8192);

        var job = await ApplyAsync(harness, [.. moves]);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Should().Be(new RebalanceResult(0, 1, 0));
        harness.RebalanceLog.Entries
            .Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(moves[0].BlobId, StringComparison.Ordinal));
    }

    /// <summary>A target that turned read-only after the plan was made is the operator changing their mind,
    /// not a broken plan: the migrator refuses it (a validation error) and the job skips that move.</summary>
    [Fact]
    public async Task A_target_that_is_no_longer_active_is_skipped()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var moves = await SeedMovesAsync(harness, a, b, 1);

        harness.Index.Partitions[b.Id].State = PartitionState.ReadOnly;

        var job = await ApplyAsync(harness, [.. moves]);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Skipped.Should().Be(1);
        (await ((IBlobRepository)harness.Index).GetByIdAsync(moves[0].BlobId, Ct))!.PartitionId.Should().Be(a.Id);
    }

    /// <summary>Another actor re-homed the blob while the copy was in flight: the compare-and-swap refuses the
    /// commit, and a bulk mover skips that blob rather than failing the plan (FS §9).</summary>
    [Fact]
    public async Task A_superseded_move_is_skipped()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var content = Payload(4096, 70);
        var first = await TestSupport.UploadAsync(harness, "/vol/race.bin", content, partitionOverride: "A");
        var second = await TestSupport.UploadAsync(harness, "/vol/race2.bin", content, partitionOverride: "A");
        var third = await TestSupport.UploadAsync(harness, "/vol/other.bin", Payload(1024, 71), partitionOverride: "A");

        harness.AdapterFor(b).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal))
            {
                // The holder changes under the migration, exactly once: the first move is superseded, the
                // second must still run.
                harness.AdapterFor(b).ThrowOn = null;
                harness.Index.Blobs[first.Node.Blob!.Id].HolderNodeId = second.Node.Node.Id;
            }

            return null;
        };

        var job = await ApplyAsync(
            harness,
            new RebalanceMove(first.Node.Blob!.Id, a.Id, b.Id, first.Node.Blob!.Size),
            new RebalanceMove(third.Node.Blob!.Id, a.Id, b.Id, third.Node.Blob!.Size));

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Should().Be(new RebalanceResult(1, 1, third.Node.Blob!.Size));
    }

    [Fact]
    public async Task A_cancel_stops_the_job_between_moves()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var moves = await SeedMovesAsync(harness, a, b, 4);

        var job = await ApplyAsync(harness, [.. moves]);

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
        CheckpointOf(finished).MovesDone.Should().Be(2);
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(2, "the moves whose turn had not come are untouched");
    }

    /// <summary>An applied plan outlives its own expiry: the job re-reads the plan row on every attempt, and a
    /// rebalance queued at 59 minutes — or resumed after a crash hours later — must still find it, however many
    /// expiry sweeps have run in between.</summary>
    [Fact]
    public async Task A_plan_that_expired_after_it_was_applied_is_still_there_for_the_job()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        for (var i = 0; i < 4; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/e{i}.bin", Payload(1024 + i, 80 + i), partitionOverride: a.Name);
        }

        var plan = await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: false, Ct);
        var job = await harness.Rebalance.ApplyAsync(plan.Id!, Ct);

        // The plan expires, and another planning run sweeps the table before the job gets to run.
        harness.Clock.Advance(TimeSpan.FromMinutes(61));
        await harness.Rebalance.PlanAsync(RebalanceModes.Even, dryRun: true, Ct);
        harness.Index.RebalancePlans.Should().ContainKey(plan.Id!);

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Moved.Should().Be(plan.Moves.Count);
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(b.Id, Ct)).Should().Be(plan.Moves.Count);
    }

    /// <summary>A crash mid-move: the checkpoint names the moves that FINISHED, so the resumed run picks up at
    /// the next one and never replays a transfer that already committed.</summary>
    [Fact]
    public async Task A_run_resumed_after_a_crash_carries_on_at_moves_done()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        var moves = await SeedMovesAsync(harness, a, b, 4);

        var job = await ApplyAsync(harness, [.. moves]);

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
        CheckpointOf(crashed).MovesDone.Should().Be(2);

        harness.AdapterFor(b).ThrowOn = null;
        await harness.Dispatcher.RecoverAfterRestartAsync(Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Moved.Should().Be(4, "the two the first attempt finished are counted once, not again");
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(a.Id, Ct)).Should().Be(0);
    }

    /// <summary>M12 (ADR-0031): a move whose holder would land beside a case sibling on a case-insensitive
    /// target is refused by the migrator before any byte moves, and the plan skips it.</summary>
    [Fact]
    public async Task A_move_onto_a_case_sibling_is_skipped()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider, capacityBytes: 16 * MiB);
        var b = harness.AddPartition("B", provider: BProvider, capacityBytes: 16 * MiB);
        await TestSupport.UploadAsync(harness, "/vol/x/Report.txt", Payload(700, 80), partitionOverride: "B");
        var colliding = (await TestSupport.UploadAsync(harness, "/vol/x/report.txt", Payload(800, 81), partitionOverride: "A")).Node.Blob!;
        var other = (await TestSupport.UploadAsync(harness, "/vol/x/other.bin", Payload(900, 82), partitionOverride: "A")).Node.Blob!;

        var job = await ApplyAsync(
            harness,
            new RebalanceMove(colliding.Id, a.Id, b.Id, colliding.Size),
            new RebalanceMove(other.Id, a.Id, b.Id, other.Size));

        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        ResultOf(finished).Should().Be(new RebalanceResult(1, 1, other.Size));
        harness.Index.Blobs[colliding.Id].PartitionId.Should().Be(a.Id);
        harness.AdapterFor(b).Objects.Should().NotContainKey("vol/x/report.txt");
        harness.RebalanceLog.Entries
            .Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(colliding.Id, StringComparison.Ordinal));
    }
}
