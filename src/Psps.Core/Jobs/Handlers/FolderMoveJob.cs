using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>folder-move</c> job (DS §8.2). The index half already happened: the job row and the
/// subtree's path rewrite were committed together by <c>NamespaceService.MoveAsync</c>, so by the time this
/// runs every node already sits at its new path and every <c>blobs.provider_ref</c> still points at the old
/// object. This job's whole business is catching the objects up, one file at a time, so that a download works
/// throughout: before a file's turn its ref is the old location, after it the new one, and there is no moment
/// in between.
///
/// <para>Only CANONICAL nodes move anything. A reference's object is not the one at its path (FS §8.1) — the
/// canonical node's is, and that node may well be outside this subtree — so a reference needs nothing at
/// all.</para>
///
/// <para><b>Resume.</b> The checkpoint records the last file finished, and the walk restarts strictly after
/// it. At most <see cref="FolderDeleteJob.CheckpointEvery"/> files can have been moved past that point by the
/// attempt that died, so exactly that many are probed with a <c>StatAsync</c> of their NEW provider path
/// first: an object already there whose ref is the one the blob row records is a file this job already moved,
/// and moving it again (onto itself) is precisely what a provider is entitled to treat as an error.
///
/// <para>The probe also covers the crash window INSIDE one file — <c>MoveAsync</c> returned, the
/// <c>blobs.provider_ref</c> update that should have followed it did not. Then the object is at its new path
/// under a ref the row has never seen, and nothing is left where the row still points; re-issuing the move
/// would call <c>MoveAsync(old ref → new path)</c> against a source that is gone, and would keep doing so on
/// every attempt for ever. So a new-path object plus an empty old path is read as this job's own unfinished
/// work and ADOPTED into the blob row rather than moved again.</para></para></summary>
public sealed class FolderMoveJob(
    NamespaceService names,
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    ILogger<FolderMoveJob> log) : IJobHandler
{
    public string Kind => JobKinds.FolderMove;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<FolderMoveParams>()
            ?? throw new InvalidOperationException("folder-move has no parameters");
        var from = VirtualPath.Parse(parameters.From);
        var to = VirtualPath.Parse(parameters.To);

        var checkpoint = ctx.Checkpoint<FolderJobCheckpoint>();
        var done = checkpoint?.Done ?? 0;
        var bytesDone = checkpoint?.BytesDone ?? 0;
        string? lastPath = checkpoint?.LastPath;

        // The subtree keeps every file it had — a move removes nothing — so the total is absolute, not
        // "what is left".
        var total = await nodes.CountLiveFilesUnderAsync(to, ct).ConfigureAwait(false);

        // Measured at enqueue and carried in the parameters, so every folder job reports `bytesTotal` the
        // same way. Nothing a move does changes it: the subtree keeps every file it had.
        var bytesTotal = parameters.BytesTotal;
        var sinceCheckpoint = 0;
        var moved = 0;

        // A run that finds no checkpoint at all is a FIRST attempt — and says so by writing one straight
        // away, so that a later attempt can tell itself apart from a first one. Without this marker a job
        // that died before its hundredth file would resume believing nothing had been moved, and would move
        // the first files onto themselves.
        var probesLeft = FolderDeleteJob.CheckpointEvery;
        if (checkpoint is null)
        {
            probesLeft = 0;
            await ctx.CheckpointAsync(
                new FolderJobCheckpoint(null, 0, 0, total),
                new JobProgress(0, total, 0, bytesTotal, null),
                ct).ConfigureAwait(false);
            uow.ResetTracking();
        }

        await foreach (var file in nodes.StreamLiveFilesUnderAsync(to, lastPath, ct).ConfigureAwait(false))
        {
            if (await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false))
            {
                throw new OperationCanceledException($"folder-move cancelled after {done} file(s)");
            }

            var probe = probesLeft > 0;
            if (probe)
            {
                probesLeft--;
            }

            if (await MoveOneAsync(ctx, file, from, to, probe, ct).ConfigureAwait(false))
            {
                moved++;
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

                // See FolderDeleteJob: one scope for the whole job means the change tracker would otherwise
                // grow by a Node and a Blob per file, and every later write would scan them. Each file is
                // re-read from the repository, so nothing tracked is needed across this point.
                uow.ResetTracking();
                sinceCheckpoint = 0;
            }
        }

        // Every folder the move emptied on the providers, deepest-first: the destination subtree's folder
        // rows mapped back onto the paths they had before the rewrite.
        var oldFolders = (await names.ListSubtreeFolderPathsAsync(to, ct).ConfigureAwait(false))
            .Select(path => NamespaceService.Remap(path, to, from))
            .ToList();
        await names.CleanProviderFoldersAsync(JobService.PartitionIdsOf(ctx.Job), oldFolders, ct).ConfigureAwait(false);

        await ctx.CheckpointAsync(
            new FolderJobCheckpoint(lastPath, done, bytesDone, total),
            new JobProgress(done, total, bytesDone, bytesTotal, null),
            ct).ConfigureAwait(false);

        log.LogInformation("Job {JobId} moved {MovedCount} object(s) of {FileCount} file(s)", ctx.Job.Id, moved, done);
    }

    /// <summary>Moves one file's object to where its node now says it is. Returns true when a provider object
    /// actually moved — false for a reference, a node with no content, and a file a previous attempt had
    /// already moved (whether or not that attempt got as far as writing the blob row).</summary>
    private async Task<bool> MoveOneAsync(JobContext ctx, Node file, VirtualPath from, VirtualPath to, bool probe, CancellationToken ct)
    {
        if (file.BlobId is null || !file.IsCanonical)
        {
            return false;
        }

        var blob = await blobs.GetByIdAsync(file.BlobId, ct).ConfigureAwait(false);
        if (blob is null)
        {
            return false;
        }

        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
        if (partition is null)
        {
            return false;
        }

        var newProviderPath = VirtualPath.Parse(file.Path).ToProviderPath();
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        if (probe)
        {
            var existing = await adapter.StatAsync(newProviderPath, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                // An object at the new path whose ref is the one this blob row already records can only be
                // this job's own earlier work, finished on both sides: both prefixes have been locked since
                // the job was created, so nothing else can have put it there.
                if (string.Equals(existing.Ref.Json, blob.ProviderRef, StringComparison.Ordinal))
                {
                    return false;
                }

                // A DIFFERENT ref, with nothing left where the row still points, is this job's own earlier
                // work finished on ONE side: the provider move landed and the blob-row update did not. Adopt
                // the object instead of re-issuing a move whose source no longer exists — that move would
                // fail now and on every attempt after it. (The old path is where the object was before the
                // subtree's paths were rewritten; files are stored as-is, mirroring the tree, so it is the
                // one place the row's ref can be pointing.)
                var oldProviderPath = NamespaceService.Remap(VirtualPath.Parse(file.Path), to, from).ToProviderPath();
                if (await adapter.StatAsync(oldProviderPath, ct).ConfigureAwait(false) is null)
                {
                    blob.ProviderRef = existing.Ref.Json;
                    if (existing.ProviderHash is not null)
                    {
                        blob.ProviderHash = existing.ProviderHash;
                        blob.ProviderHashKind = existing.ProviderHashKind;
                    }

                    await blobs.UpdateAsync(blob, ct).ConfigureAwait(false);
                    log.LogInformation("Job {JobId} adopted the already-moved object of blob {BlobId}", ctx.Job.Id, blob.Id);
                    return false;
                }
            }
        }

        var result = await adapter.MoveAsync(new ProviderRef(blob.ProviderRef), newProviderPath, ct).ConfigureAwait(false);
        blob.ProviderRef = result.Ref.Json;
        result.ApplyTo(blob);
        await blobs.UpdateAsync(blob, ct).ConfigureAwait(false);
        return true;
    }
}
