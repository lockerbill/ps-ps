using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Services.Rebalance;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>rebalance</c> job (FS §9, DS §8.6): it executes a stored plan's moves in order, each one
/// through <see cref="BlobMigrator"/> — the only thing that moves bytes between partitions. Like the drain,
/// it performs no provider I/O of its own, and in particular deletes nothing: the one delete in a migration is
/// the source delete the migrator makes after its own commit (FS §7).
///
/// <para><b>The plan is old.</b> Up to an hour passes between planning and applying, and more while the job
/// runs, so every move is re-checked against the index at the moment its turn comes: a blob that is no longer
/// on the partition the plan named has already been moved by somebody else, and a blob that is gone was
/// deleted. Neither is an error — the plan simply described a world that has moved on — so both are skipped
/// and counted, as are the reasons one blob can be unmovable right now (no room, a partition switched off, a
/// locked holder path, a row that changed under the copy, a target that has since been made read-only).</para>
///
/// <para><b>Resume.</b> The checkpoint is an index into the plan's move list, written after each move
/// finishes, so a resumed run never replays a transfer that already committed. <c>moved</c> is derived from
/// it (<c>movesDone − skipped</c>) rather than counted separately, which is what keeps the report right
/// across a restart.</para></summary>
public sealed class RebalanceJob(
    IRebalancePlanRepository plans,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    BlobMigrator migrator,
    IUnitOfWork uow,
    ILogger<RebalanceJob> log) : IJobHandler
{
    public string Kind => JobKinds.Rebalance;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<RebalanceParams>()
            ?? throw new InvalidOperationException("rebalance has no parameters");

        var plan = await plans.GetByIdAsync(parameters.PlanId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Rebalance plan '{parameters.PlanId}' no longer exists.");

        var moves = JsonSerializer.Deserialize<List<RebalanceMove>>(plan.MovesJson)
            ?? throw new InvalidOperationException($"Rebalance plan '{plan.Id}' has no readable moves.");

        var checkpoint = ctx.Checkpoint<RebalanceCheckpoint>() ?? new RebalanceCheckpoint(0, 0, 0);
        var done = Math.Clamp(checkpoint.MovesDone, 0, moves.Count);
        var bytesDone = checkpoint.BytesDone;
        var skipped = checkpoint.Skipped;
        var bytesTotal = moves.Sum(m => m.Size);
        var moved = new MovedBytes();

        while (done < moves.Count)
        {
            var move = moves[done];
            moved.Reset();

            try
            {
                await ExecuteAsync(move, ctx.Job.Id, moved, ct).ConfigureAwait(false);
                bytesDone += moved.Total;
            }
            catch (PspsException ex) when (IsSkippable(ex))
            {
                // One move that cannot happen is not a reason to abandon the rest of the plan: the whole
                // point of a rebalance is the aggregate, and the operator can plan again for whatever is
                // left. The blob is named because that is what has to be looked at.
                skipped++;
                log.LogWarning(
                    "Job {JobId} skipped blob {BlobId} on the way to partition {PartitionId}: {Reason}",
                    ctx.Job.Id,
                    move.BlobId,
                    move.To,
                    ex.Message);
            }

            done++;

            // Polled between moves, and BEFORE the checkpoint rather than at the top of the next one, so a
            // cancel that landed during the transfer stops the plan one move earlier; the checkpoint's own
            // write is narrow (DS §8.9), which is what makes a cancel landing inside that window harmless.
            var cancelled = await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false);

            await ctx.CheckpointAsync(
                new RebalanceCheckpoint(done, bytesDone, skipped),
                new JobProgress(done, moves.Count, bytesDone, bytesTotal, move.BlobId),
                ct).ConfigureAwait(false);

            // One scope for the whole job, so the change tracker would otherwise grow by a blob, a node and
            // two partitions per move. Everything the next move needs is re-read.
            uow.ResetTracking();

            if (cancelled)
            {
                throw new OperationCanceledException($"rebalance cancelled after {done} move(s)");
            }
        }

        ctx.SetResult(new RebalanceResult(done - skipped, skipped, bytesDone));
        log.LogInformation(
            "Job {JobId} applied rebalance plan {PlanId}: {Moved} move(s), {Skipped} skipped, {Bytes} bytes",
            ctx.Job.Id,
            plan.Id,
            done - skipped,
            skipped,
            bytesDone);
    }

    /// <summary>One move, re-checked against the index as it stands NOW. A blob that has gone, or that is no
    /// longer on the partition the plan named, is reported as a skip through the same exception the migrator
    /// would raise, so the caller has one place that counts them.</summary>
    private async Task ExecuteAsync(RebalanceMove move, string jobId, IProgress<long> bytes, CancellationToken ct)
    {
        var blob = await blobs.GetByIdAsync(move.BlobId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"blob '{move.BlobId}' no longer exists");

        if (!string.Equals(blob.PartitionId, move.From, StringComparison.Ordinal))
        {
            throw new MigrationSupersededException(blob.Id);
        }

        var target = await partitions.GetByIdAsync(move.To, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"partition '{move.To}' no longer exists");

        await migrator.MigrateAsync(blob, target, jobId, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>The reasons ONE move may be impossible while the rest of the plan is fine — the drain's list
    /// (DS §8.6) plus <see cref="ValidationException"/>. A drain chooses its own targets, so a validation
    /// error there is a bug; a rebalance executes targets chosen up to an hour earlier, so "that partition is
    /// read-only now" is the operator having changed their mind, which is exactly a skip. A
    /// <see cref="ConflictException"/> (the holder's path differs only by letter case from a sibling on a
    /// case-insensitive target, ADR-0031) is skipped for the drain's reason: that one blob cannot go to that
    /// target, and the rest of the plan can.</summary>
    private static bool IsSkippable(PspsException ex) =>
        ex is InsufficientStorageException
            or PartitionUnavailableException
            or JobConflictException
            or ConflictException
            or MigrationSupersededException
            or IntegrityException
            or ValidationException
            or NotFoundException
            or InvalidPathException;

    /// <summary>What one migration actually streamed. Reset per move, so a copy that failed part-way through
    /// adds nothing to the job's <c>bytesDone</c>.</summary>
    private sealed class MovedBytes : IProgress<long>
    {
        private long _total;

        public long Total => Interlocked.Read(ref _total);

        public void Report(long value) => Interlocked.Add(ref _total, value);

        public void Reset() => Interlocked.Exchange(ref _total, 0);
    }
}
