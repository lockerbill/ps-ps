using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>folder-copy</c> job (FS §3.3, DS §8.2): the source subtree's folder rows are mirrored under
/// the destination, then every file is copied through the ordinary single-file
/// <see cref="NamespaceService.CopyAsync"/> — so the copy is dedup-aware exactly the way a one-file copy is
/// (a reference and no bytes at all in <c>dedup.mode: reference</c>, a real placement-driven object copy with
/// it off), and placement, capacity and partition rules are the ones Core already has.
///
/// <para>Only the DESTINATION prefix is locked: the source is read, never written.</para>
///
/// <para><b>Resume.</b> The checkpoint records the last source file copied, and the walk restarts after it. A
/// destination that already holds the source's content — the same blob with dedup on, the same digest and
/// size without — is a file this job already copied, so it is skipped rather than refused as an
/// <c>AlreadyExists</c>.</para></summary>
public sealed class FolderCopyJob(
    NamespaceService names,
    INodeRepository nodes,
    IBlobRepository blobs,
    IUnitOfWork uow,
    ILogger<FolderCopyJob> log) : IJobHandler
{
    public string Kind => JobKinds.FolderCopy;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<FolderCopyParams>()
            ?? throw new InvalidOperationException("folder-copy has no parameters");
        var from = VirtualPath.Parse(parameters.From);
        var to = VirtualPath.Parse(parameters.To);

        var checkpoint = ctx.Checkpoint<FolderJobCheckpoint>();
        var done = checkpoint?.Done ?? 0;
        var bytesDone = checkpoint?.BytesDone ?? 0;
        string? lastPath = checkpoint?.LastPath;

        // Folder rows first, in one transaction, so an empty source folder is reproduced rather than lost and
        // every file below already has a parent to be created under. Idempotent, so a resumed run just
        // re-confirms them.
        await uow.RunInTransactionAsync(innerCt => names.CopyFolderRowsAsync(from, to, innerCt), ct).ConfigureAwait(false);

        // A copy never shrinks the subtree it is counting — the SOURCE is only read — so re-measuring on a
        // resume would give the same answer. The checkpoint is still the authority once it exists, and a
        // first attempt still writes the marker before its first file, so that all three folder jobs record
        // the size of the job the same way and a reader of `checkpoint_json` need not know which kind wrote
        // it.
        var total = checkpoint is { Total: > 0 }
            ? checkpoint.Total
            : await nodes.CountLiveFilesUnderAsync(from, ct).ConfigureAwait(false);

        // Measured at enqueue and carried in the parameters, so every folder job reports `bytesTotal` the
        // same way. A copy only READS the source, so this stays true for the life of the job.
        var bytesTotal = parameters.BytesTotal;
        var sinceCheckpoint = 0;
        var copied = 0;

        if (checkpoint is null)
        {
            await ctx.CheckpointAsync(
                new FolderJobCheckpoint(null, 0, 0, total),
                new JobProgress(0, total, 0, bytesTotal, null),
                ct).ConfigureAwait(false);
            uow.ResetTracking();
        }

        await foreach (var file in nodes.StreamLiveFilesUnderAsync(from, lastPath, ct).ConfigureAwait(false))
        {
            if (await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false))
            {
                throw new OperationCanceledException($"folder-copy cancelled after {done} file(s)");
            }

            var sourcePath = VirtualPath.Parse(file.Path);
            var destinationPath = NamespaceService.Remap(sourcePath, from, to);

            if (!await AlreadyCopiedAsync(file, destinationPath, ct).ConfigureAwait(false))
            {
                await names.CopyAsync(sourcePath, destinationPath, overwrite: false, ct).ConfigureAwait(false);
                copied++;
            }

            done++;
            bytesDone += file.Size;
            lastPath = file.Path;

            if (++sinceCheckpoint >= FolderDeleteJob.CheckpointEvery)
            {
                await ctx.CheckpointAsync(
                    new FolderJobCheckpoint(lastPath, done, bytesDone, total),
                    new JobProgress(done, total, bytesDone, bytesTotal, lastPath),
                    ct).ConfigureAwait(false);

                // See FolderDeleteJob: one scope for the whole job, so the tracker is cleared at every
                // checkpoint. The copy re-reads every row it touches on the next pass of the loop.
                uow.ResetTracking();
                sinceCheckpoint = 0;
            }
        }

        await ctx.CheckpointAsync(
            new FolderJobCheckpoint(lastPath, done, bytesDone, total),
            new JobProgress(done, total, bytesDone, bytesTotal, null),
            ct).ConfigureAwait(false);

        log.LogInformation("Job {JobId} copied {CopiedCount} file(s) of {FileCount}", ctx.Job.Id, copied, done);
    }

    /// <summary>True when the destination already holds this source file's content, which — the destination
    /// being locked for the life of the job — can only be this job's own earlier work.</summary>
    private async Task<bool> AlreadyCopiedAsync(Node file, VirtualPath destinationPath, CancellationToken ct)
    {
        var existing = await nodes.GetLiveByPathAsync(destinationPath, ct).ConfigureAwait(false);
        if (existing is null || existing.Kind != NodeKind.File || existing.BlobId is null || file.BlobId is null)
        {
            return false;
        }

        if (string.Equals(existing.BlobId, file.BlobId, StringComparison.Ordinal))
        {
            return true;
        }

        var sourceBlob = await blobs.GetByIdAsync(file.BlobId, ct).ConfigureAwait(false);
        var destinationBlob = await blobs.GetByIdAsync(existing.BlobId, ct).ConfigureAwait(false);

        return sourceBlob is not null
            && destinationBlob is not null
            && sourceBlob.Size == destinationBlob.Size
            && string.Equals(sourceBlob.Sha256, destinationBlob.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
