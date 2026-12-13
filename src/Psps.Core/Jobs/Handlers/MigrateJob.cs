using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>migrate</c> job (FS §9, DS §8.6): one blob, one <see cref="BlobMigrator"/> call. Everything
/// interesting — the reservation, the hashing copy, the compare-and-swap commit, the source delete — lives in
/// the migrator, because <c>drain</c> and <c>rebalance</c> do the very same thing many times over.
///
/// <para>This job is ONE item, so it has nothing to checkpoint between items: the checkpoint is written after
/// the migrator returns, and its only reader is a run resumed after a crash in the window between the commit
/// and this job's terminal write. Such a run finds the blob already on the target and stops rather than
/// migrating it "again" — which would be refused as "already on that partition" and would fail a job that in
/// fact succeeded.</para>
///
/// <para>A <see cref="MigrationSupersededException"/> FAILS the job, deliberately. A drain skips a superseded
/// blob and moves on because it has thousands more; a single migrate is a user's request for THIS file, and
/// "somebody else moved it while I was copying" is an answer the user has to see.</para></summary>
public sealed class MigrateJob(
    IBlobRepository blobs,
    IPartitionRepository partitions,
    BlobMigrator migrator,
    ILogger<MigrateJob> log) : IJobHandler
{
    public string Kind => JobKinds.Migrate;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<MigrateParams>()
            ?? throw new InvalidOperationException("migrate has no parameters");

        var blob = await blobs.GetByIdAsync(parameters.BlobId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Blob '{parameters.BlobId}' no longer exists.");
        var target = await partitions.GetByIdAsync(parameters.ToPartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{parameters.ToPartitionId}' no longer exists.");

        var from = blob.PartitionId;
        var alreadyDone = ctx.Checkpoint<MigrateCheckpoint>() is { Done: true }
            || string.Equals(from, parameters.ToPartitionId, StringComparison.Ordinal);

        if (!alreadyDone)
        {
            await ctx.CheckpointAsync(
                new MigrateCheckpoint(false),
                new JobProgress(0, 1, 0, parameters.Bytes, parameters.Path),
                ct).ConfigureAwait(false);

            var transferred = new TransferredBytes();
            var outcome = await migrator.MigrateAsync(blob, target, ctx.Job.Id, transferred, ct).ConfigureAwait(false);

            await ctx.CheckpointAsync(
                new MigrateCheckpoint(true),
                new JobProgress(1, 1, transferred.Total, parameters.Bytes, null),
                ct).ConfigureAwait(false);

            ctx.SetResult(new MigrateResult(outcome.BlobId, outcome.Bytes, outcome.FromPartitionId, outcome.ToPartitionId));
            log.LogInformation("Job {JobId} migrated blob {BlobId} to partition {PartitionId}", ctx.Job.Id, outcome.BlobId, outcome.ToPartitionId);
            return;
        }

        // A previous attempt got the commit in. `from` is the blob's partition as this run found it, which is
        // the target — the only truth still visible, and the report says so rather than inventing one.
        await ctx.CheckpointAsync(
            new MigrateCheckpoint(true),
            new JobProgress(1, 1, parameters.Bytes, parameters.Bytes, null),
            ct).ConfigureAwait(false);

        ctx.SetResult(new MigrateResult(parameters.BlobId, parameters.Bytes, from, parameters.ToPartitionId));
        log.LogInformation(
            "Job {JobId} found blob {BlobId} already on partition {PartitionId}; a previous attempt committed it",
            ctx.Job.Id,
            parameters.BlobId,
            parameters.ToPartitionId);
    }

    /// <summary>Adds up what the copy actually streamed, so the job's final <c>bytesDone</c> is the bytes that
    /// moved rather than the size the enqueue predicted.</summary>
    private sealed class TransferredBytes : IProgress<long>
    {
        private long _total;

        public long Total => Interlocked.Read(ref _total);

        public void Report(long value) => Interlocked.Add(ref _total, value);
    }
}
