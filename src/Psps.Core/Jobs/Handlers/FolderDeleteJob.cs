using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>folder-delete</c> job (FS §3.3, §7, DS §8.2): every file under the locked prefix goes to
/// the trash — or, with <c>permanent</c>, is removed outright — and the folder rows go last.
///
/// <para><b>Why it is resumable.</b> A subtree of n files is n provider round trips, any one of which can
/// fail or be interrupted; the job checkpoints every <see cref="CheckpointEvery"/> files and checks for a
/// cancellation between each one. Resume needs no cleverness at all here: a file that was already trashed is
/// no longer LIVE, so the same "stream the live files under this path" query that drove the first attempt
/// simply does not hand it back a second time. That is also what makes a re-queued job idempotent.</para>
///
/// <para>Provider folders are offered to <c>DeleteFolderIfEmptyAsync</c> once, at the very end, deepest-first
/// — not once per file, which for a big subtree would be one wasted provider call per file.</para></summary>
public sealed class FolderDeleteJob(
    NamespaceService names,
    INodeRepository nodes,
    IUnitOfWork uow,
    ILogger<FolderDeleteJob> log) : IJobHandler
{
    /// <summary>Files between checkpoints. One row write per 100 files is cheap; the price of a crash is at
    /// most re-walking that many already-trashed rows, which cost nothing to skip.</summary>
    public const int CheckpointEvery = 100;

    public string Kind => JobKinds.FolderDelete;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<FolderDeleteParams>()
            ?? throw new InvalidOperationException("folder-delete has no parameters");
        var root = VirtualPath.Parse(parameters.Path);

        var checkpoint = ctx.Checkpoint<FolderJobCheckpoint>();
        string? lastPath = checkpoint?.LastPath;

        var remaining = await nodes.CountLiveFilesUnderAsync(root, ct).ConfigureAwait(false);
        var remainingBytes = await nodes.SumLiveFileBytesUnderAsync(root, ct).ConfigureAwait(false);

        // The size of the subtree in BYTES, measured once at enqueue and carried in the parameters, for the
        // same reason `total` is carried in the checkpoint: a trashed file is out of the live set, so
        // re-measuring here would only ever report what remains.
        var bytesTotal = parameters.BytesTotal;

        // Total is the size of the whole job, measured once by the run that first saw it and carried in the
        // checkpoint from then on: trashing a file takes it OUT of the live set, so re-counting on a resume
        // would only ever report what REMAINS.
        var total = checkpoint is { Total: > 0 } ? checkpoint.Total : remaining;

        // Done is DERIVED from those two rather than carried, because the files this job trashed between its
        // last checkpoint and the crash are already out of the live set and out of the checkpoint: a resume
        // that trusted checkpoint.Done would finish reporting fewer files than it actually deleted. What is
        // gone is exactly what is done.
        var done = total - remaining;

        // Derived the same way, and for the same reason: the files trashed between the last checkpoint and a
        // crash are out of both the live set and the checkpoint, so a resume that carried the checkpoint's own
        // `bytesDone` would report fewer bytes than it really removed — and would disagree with `done`.
        var bytesDone = bytesTotal - remainingBytes;
        var sinceCheckpoint = 0;

        // A run that finds no checkpoint is a FIRST attempt, and says so by writing one before it touches a
        // single file — the marker whose only real cargo is `total`. Without it a crash before the hundredth
        // file would leave no checkpoint at all, and the resumed run would re-measure the job from a live set
        // this attempt had already shrunk: the files it really trashed would vanish from both counters.
        if (checkpoint is null)
        {
            await ctx.CheckpointAsync(
                new FolderJobCheckpoint(null, done, bytesDone, total),
                new JobProgress(done, total, bytesDone, bytesTotal, null),
                ct).ConfigureAwait(false);
            uow.ResetTracking();
        }

        // No `afterPath`: trashing (or permanently removing) a file takes it out of the live set, so the live
        // stream IS the "not done yet" list, and a resumed run picks up exactly where the last one stopped
        // without trusting the checkpoint to be the truth about what got done.
        await foreach (var file in nodes.StreamLiveFilesUnderAsync(root, null, ct).ConfigureAwait(false))
        {
            if (await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false))
            {
                throw new OperationCanceledException($"folder-delete cancelled after {done} file(s)");
            }

            await names.RemoveFileAsync(file, parameters.Permanent, ct).ConfigureAwait(false);

            done++;
            bytesDone += file.Size;
            lastPath = file.Path;

            if (++sinceCheckpoint >= CheckpointEvery)
            {
                await ctx.CheckpointAsync(
                    new FolderJobCheckpoint(lastPath, done, bytesDone, total),
                    new JobProgress(done, total, bytesDone, bytesTotal, lastPath),
                    ct).ConfigureAwait(false);

                // One scope, and therefore one DbContext, lives for the whole run of a job. Every row this
                // batch updated is still tracked, and each later write would scan all of them — so the cost
                // of a file would grow with how far into the subtree the job is. Nothing tracked is needed
                // across this point: the loop re-reads each row it touches.
                uow.ResetTracking();
                sinceCheckpoint = 0;
            }
        }

        // The folder rows are not content: nothing about them can be trashed, and they only go once every
        // file beneath them has.
        var folderPaths = await names.DeleteFolderRowsAsync(root, ct).ConfigureAwait(false);
        await names.CleanProviderFoldersAsync(JobService.PartitionIdsOf(ctx.Job), folderPaths, ct).ConfigureAwait(false);

        await ctx.CheckpointAsync(
            new FolderJobCheckpoint(lastPath, done, bytesDone, total),
            new JobProgress(done, total, bytesDone, bytesTotal, null),
            ct).ConfigureAwait(false);

        log.LogInformation(
            "Job {JobId} removed {FileCount} file(s) and {FolderCount} folder row(s)",
            ctx.Job.Id,
            done,
            folderPaths.Count);
    }
}
