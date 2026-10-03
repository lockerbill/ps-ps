using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>drain</c> job (FS §4.2, §9, DS §8.6): walk every blob a partition still holds and hand each
/// one to <see cref="BlobMigrator"/>, which is the only thing that moves bytes between partitions. The drain
/// itself never touches a provider — in particular it deletes nothing, because the only delete a migration is
/// allowed to make is the source delete the migrator performs after its own commit (FS §7).
///
/// <para>Targets are chosen per blob by the placement algorithm with the draining partition EXCLUDED, so the
/// rules apply to the move exactly as they would to a fresh upload. A trashed holder is placed by its
/// <c>originalPath</c>: its slot is not a virtual path, but the rules were written about the path the file
/// used to have.</para>
///
/// <para><b>Passes.</b> A blob can be unmovable right now and movable in a minute — a target that was full
/// has room once earlier blobs landed elsewhere, a locked path is released by the folder job that held it, a
/// superseded row settles. So a pass that skipped something but moved something else earns another pass: it
/// made progress, and there is no count of attempts at which progress stops being worth having. The loop is
/// bounded without a cap, because a pass that runs again has strictly fewer blobs on the partition than the
/// one before it and nothing new is ever placed on a draining partition. A pass that moved NOTHING has
/// nothing left to change and fails the job, naming the count and the last reason — the partition keeps its
/// blobs and is NOT marked drained.</para>
///
/// <para><b>Stopping.</b> The partition row is re-read before every blob: an operator who takes the partition
/// out of <c>draining</c> stops the job at the next blob boundary, and it finishes <c>succeeded</c> reporting
/// what it did move rather than failing over an instruction that was withdrawn.</para></summary>
public sealed class DrainJob(
    IBlobRepository blobs,
    INodeRepository nodes,
    IPartitionRepository partitions,
    PlacementService placement,
    BlobMigrator migrator,
    IUnitOfWork uow,
    ILogger<DrainJob> log) : IJobHandler
{
    public string Kind => JobKinds.Drain;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<DrainParams>()
            ?? throw new InvalidOperationException("drain has no parameters");

        var partition = await partitions.GetByIdAsync(parameters.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{parameters.PartitionId}' no longer exists.");

        var checkpoint = ctx.Checkpoint<DrainCheckpoint>() ?? new DrainCheckpoint(null, 1, 0, 0, 0, null);
        var pass = Math.Max(1, checkpoint.Pass);
        var cursor = checkpoint.LastBlobId;
        var done = checkpoint.Done;
        var bytesDone = checkpoint.BytesDone;
        var skipped = checkpoint.SkippedThisPass;
        var reason = checkpoint.LastSkipReason;
        var moved = new MovedBytes();

        while (true)
        {
            var migratedThisPass = 0;

            // Re-measured at the top of every pass rather than once: what is left IS the total for a job whose
            // whole point is emptying the partition, and both figures shrink as it works.
            var total = done + await partitions.CountBlobsAsync(partition.Id, ct).ConfigureAwait(false);
            var bytesTotal = bytesDone + await blobs.SumSizeByPartitionAsync(partition.Id, ct).ConfigureAwait(false);

            await foreach (var blob in blobs.StreamByPartitionAsync(partition.Id, cursor, ct).ConfigureAwait(false))
            {
                // The instruction can be withdrawn while the job runs (a PATCH back to active), and a drain
                // that kept emptying a partition nobody is draining any more would be moving bytes for
                // nothing.
                var current = await partitions.GetByIdAsync(partition.Id, ct).ConfigureAwait(false);
                if (current is not { State: PartitionState.Draining })
                {
                    log.LogInformation(
                        "Job {JobId} stopped after {BlobCount} blob(s): partition {PartitionId} is no longer draining",
                        ctx.Job.Id,
                        done,
                        partition.Id);

                    await ctx.CheckpointAsync(
                        new DrainCheckpoint(cursor, pass, done, bytesDone, skipped, reason),
                        new JobProgress(done, total, bytesDone, bytesTotal, null),
                        ct).ConfigureAwait(false);

                    ctx.SetResult(new DrainResult(done, bytesDone, pass));
                    return;
                }

                moved.Reset();
                try
                {
                    var target = await ChooseTargetAsync(blob, partition, ct).ConfigureAwait(false);
                    await migrator.MigrateAsync(blob, target, ctx.Job.Id, moved, ct).ConfigureAwait(false);

                    done++;
                    migratedThisPass++;
                    bytesDone += moved.Total;
                }
                catch (PspsException ex) when (IsSkippable(ex))
                {
                    // One blob that cannot move right now is not a reason to abandon the thousands that can.
                    // The reason is remembered — with the blob it belongs to, because that is what an operator
                    // has to go and look at — so the job's own failure message can name it if the next pass
                    // gets no further.
                    skipped++;
                    reason = $"blob {blob.Id}: {ex.Message}";
                    log.LogWarning(
                        "Job {JobId} skipped blob {BlobId} on pass {Pass}: {Reason}",
                        ctx.Job.Id,
                        blob.Id,
                        pass,
                        ex.Message);
                }

                cursor = blob.Id;

                // Polled between items, and deliberately BEFORE the checkpoint rather than at the top of the
                // next one: reading it here stops the drain one blob earlier, which is what makes a cancel
                // during a blob take effect at the end of THAT blob. The checkpoint's own write is narrow —
                // two columns, never the row (DS §8.9) — which is what makes a cancel landing inside the
                // window between this poll and that write harmless.
                var cancelled = await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false);

                await ctx.CheckpointAsync(
                    new DrainCheckpoint(cursor, pass, done, bytesDone, skipped, reason),
                    new JobProgress(done, total, bytesDone, bytesTotal, blob.Id),
                    ct).ConfigureAwait(false);

                // One scope for the whole job, so the change tracker would otherwise grow by a blob, a node
                // and two partitions per item (see FolderMoveJob). Everything the next blob needs is re-read.
                uow.ResetTracking();

                if (cancelled)
                {
                    throw new OperationCanceledException($"drain cancelled after {done} blob(s)");
                }
            }

            var remaining = await partitions.CountBlobsAsync(partition.Id, ct).ConfigureAwait(false);
            if (remaining == 0)
            {
                await MarkDrainedAsync(partition.Id, ct).ConfigureAwait(false);
                await ctx.CheckpointAsync(
                    new DrainCheckpoint(cursor, pass, done, bytesDone, skipped, reason),
                    new JobProgress(done, done, bytesDone, bytesDone, null),
                    ct).ConfigureAwait(false);

                ctx.SetResult(new DrainResult(done, bytesDone, pass));
                log.LogInformation(
                    "Job {JobId} drained partition {PartitionId}: {BlobCount} blob(s), {Bytes} bytes, {Passes} pass(es)",
                    ctx.Job.Id,
                    partition.Id,
                    done,
                    bytesDone,
                    pass);
                return;
            }

            // A pass that moved something earns another one, however many have run: it made progress, and the
            // loop cannot run away because the partition has strictly fewer blobs than it did at the top of
            // this pass and a draining partition is never placed on. Only a pass that moved NOTHING has run
            // out of things that could change.
            if (migratedThisPass == 0)
            {
                // The checkpoint this job dies on opens a FRESH pass rather than keeping the cursor it
                // reached, because FS §16 promises a re-queued job "resumes from its checkpoint, skips what
                // it already did, and completes". Keeping the last blob id would have the resumed run stream
                // from behind the end of the partition, find nothing, and fail again on this same reason
                // without touching a blob — however much room the operator has freed in the meantime. The
                // counters that belong to the pass that failed are reset with it; `done` and `bytesDone` are
                // the job's own total and carry over.
                await ctx.CheckpointAsync(
                    new DrainCheckpoint(null, pass + 1, done, bytesDone, 0, null),
                    new JobProgress(done, total, bytesDone, bytesTotal, null),
                    ct).ConfigureAwait(false);

                throw new InvalidOperationException(
                    $"{(skipped > 0 ? skipped : remaining)} blob(s) could not be migrated off '{partition.Name}': " +
                    (reason ?? "no blob on the partition could be moved"));
            }

            pass++;
            cursor = null;
            skipped = 0;

            // The reason goes with the count it belonged to. Carrying it into the next pass would let a
            // failure message name something that did not happen in the pass that failed.
            reason = null;

            await ctx.CheckpointAsync(
                new DrainCheckpoint(null, pass, done, bytesDone, 0, null),
                new JobProgress(done, total, bytesDone, bytesTotal, null),
                ct).ConfigureAwait(false);
            uow.ResetTracking();
        }
    }

    /// <summary>The reasons ONE blob may be unmovable while the rest of the partition is fine: no room
    /// (507), a partition switched off or unreachable (503), a locked holder path (409), a row that moved
    /// under the copy, bytes that do not hash to what the index records, and two shapes of damaged row that
    /// only this blob has — a holder node (or partition row) that is no longer there
    /// (<see cref="NotFoundException"/>), and a holder whose recorded path will not parse, which the trash
    /// slot's own name is derived from (<see cref="InvalidPathException"/>). A holder whose path differs only
    /// by letter case from a sibling already on a case-insensitive target is one more
    /// (<see cref="ConflictException"/>, ADR-0031). The drain tries only its first-choice target
    /// (<see cref="ChooseTargetAsync"/>), so a case conflict there fails the pass even when another partition
    /// could hold the blob, and a requeue makes the same choice again. The failed pass names the blob in the
    /// job's error; the operator resolves it (a rename, or a placement rule or <c>psps migrate --to</c> that
    /// sends it to another partition) and requeues. None of those is a reason to
    /// abandon the thousands of blobs that are fine. Everything else — a validation error in the target this
    /// job chose, above all — is a bug in the drain and must fail the job rather than be counted and
    /// forgotten.</summary>
    private static bool IsSkippable(PspsException ex) =>
        ex is InsufficientStorageException
            or PartitionUnavailableException
            or JobConflictException
            or ConflictException
            or MigrationSupersededException
            or IntegrityException
            or NotFoundException
            or InvalidPathException;

    /// <summary>Where this blob should go: the placement algorithm's first candidate for the holder's path,
    /// with the draining partition excluded. Throws the placement family (507 above all) when nothing can
    /// take it, and <see cref="NotFoundException"/>/<see cref="InvalidPathException"/> when the index no
    /// longer says where this blob belongs; the caller counts all of them as a skip, naming the blob.</summary>
    private async Task<Partition> ChooseTargetAsync(Blob blob, Partition source, CancellationToken ct)
    {
        var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"its holder node '{blob.HolderNodeId}' no longer exists.");

        // A trashed holder has no live path, but the rules were written about the path the file HAD, which is
        // what its trash entry records.
        var path = holder.State == NodeState.Trashed
            ? VirtualPath.Parse(holder.TrashOriginalPath ?? holder.Path)
            : VirtualPath.Parse(holder.Path);

        var decision = await placement.ChooseAsync(path, blob.Size, null, source.Id, ct).ConfigureAwait(false);
        return decision.Candidates[0];
    }

    /// <summary>FS §4.2's <c>drained: true</c>, written from a RE-READ row and only while the partition is
    /// still draining: an operator who switched it back to <c>active</c> in the meantime did not ask for a
    /// flag saying the drain finished.
    ///
    /// <para>The re-read and the write are ONE transaction. <c>IPartitionRepository.UpdateAsync</c> writes
    /// every column a user's edit owns, so a PATCH committing between a bare read and a bare write would be
    /// silently undone — the partition put back to <c>draining</c> with <c>drained: true</c>, and the
    /// patch's other edits reverted with it.</para></summary>
    private Task MarkDrainedAsync(string partitionId, CancellationToken ct) =>
        uow.RunInTransactionAsync(
            async innerCt =>
            {
                var current = await partitions.GetByIdAsync(partitionId, innerCt).ConfigureAwait(false);
                if (current is not { State: PartitionState.Draining })
                {
                    return;
                }

                current.Drained = true;
                await partitions.UpdateAsync(current, innerCt).ConfigureAwait(false);
            },
            ct);

    /// <summary>What one migration actually streamed. Reset per blob, so a copy that failed part-way through
    /// adds nothing to the job's <c>bytesDone</c>.</summary>
    private sealed class MovedBytes : IProgress<long>
    {
        private long _total;

        public long Total => Interlocked.Read(ref _total);

        public void Report(long value) => Interlocked.Add(ref _total, value);

        public void Reset() => Interlocked.Exchange(ref _total, 0);
    }
}
