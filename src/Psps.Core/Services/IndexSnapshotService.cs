using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Index snapshots (FS §11, DS §8.8): export the database, gzip it, and leave one copy per target
/// partition at <c>.psps-index/psps-index-&lt;UTC&gt;.db.gz</c>, keeping the last
/// <c>index.snapshotsToKeep</c> of them.
///
/// <para><b>Why it is a copy of the index and not of the files.</b> The providers already hold the files; what
/// no provider holds is the namespace — folders, dedup references, rules, keys, trash entries — and a rescan
/// cannot rebuild those (FS §11). The snapshot is that missing half, which is why it goes where the files
/// are.</para>
///
/// <para><b>A partition that refuses a copy does not cost the others theirs.</b> Each target is tried on its
/// own and a failure is logged and stepped over; the run fails only if NOTHING accepted the snapshot, because
/// a backup that reached nowhere is not a backup. Nothing here buffers a user file: the only thing that
/// touches the disk is the index's own gzip, in <c>&lt;dataDir&gt;/snapshots/</c>, and it is deleted whether
/// the run succeeds or fails.</para>
///
/// <para><b>The one delete.</b> Retention is on FS §7's closed list of code paths allowed to delete a provider
/// object, and it is the only delete in this file: it removes older copies of the index, never anything a
/// user put there. A provider that refuses the delete keeps its row, so the next run tries again rather than
/// losing track of an object nothing points at.</para></summary>
public sealed class IndexSnapshotService(
    IIndexExporter exporter,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IIndexSnapshotRepository snapshots,
    JobService jobs,
    IPspsSettings settings,
    IClock clock,
    string dataDir,
    ILogger<IndexSnapshotService> log)
{
    /// <summary>The tag that says "put the index backups here" (FS §11). Any partition carrying it is a
    /// target; when none does, every active partition is.</summary>
    public const string BackupTag = "index-backup";

    /// <summary>Where the working copy lives while it is being written and uploaded — inside the data
    /// directory, never beside the index itself, so a half-written export can never be mistaken for one.</summary>
    private string WorkingDirectory => Path.Combine(dataDir, "snapshots");

    /// <summary>Runs one snapshot end to end. Checkpoints after each partition, so a crash costs at most the
    /// upload that was in flight.</summary>
    public async Task<IndexSnapshotResult> CreateAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var checkpoint = ctx.Checkpoint<IndexSnapshotCheckpoint>();
        var done = new List<string>(checkpoint?.DonePartitionIds ?? []);
        var resumed = checkpoint?.Name is { Length: > 0 } resumedName
            ? (Name: resumedName, Archive: Path.Combine(WorkingDirectory, resumedName))
            : default;

        string name;
        string archive;

        if (resumed.Archive is { } existing && File.Exists(existing))
        {
            (name, archive) = resumed;
        }
        else
        {
            // Either a first run, or a resumed one whose working copy is gone. Re-exporting under the OLD
            // name would put two different databases behind one name across partitions, so the run starts
            // over: a fresh name, and every target written again.
            done.Clear();
            name = IndexPaths.SnapshotName(clock.UtcNow);
            archive = Path.Combine(WorkingDirectory, name);
            await ExportAsync(archive, ct).ConfigureAwait(false);
        }

        try
        {
            return await UploadAsync(ctx, name, archive, done, ct).ConfigureAwait(false);
        }
        finally
        {
            Discard(archive);
        }
    }

    /// <summary><c>POST /v1/index/snapshot</c> (FS §13, admin): enqueues the job that does the work. It
    /// declares no partitions and no locked prefixes (DS §8.9) — it writes only under the reserved
    /// <c>.psps-index/</c> prefix, which no user path can name, so there is nothing for another job to be
    /// kept away from; the singleton rule (<see cref="JobKinds.Singletons"/>) is what keeps two snapshots of
    /// the same index from fighting.</summary>
    public Task<Job> EnqueueAsync(CancellationToken ct) =>
        jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), ct);

    /// <summary>Every recorded snapshot, newest first — what <c>GET /v1/index/snapshots</c> shows.</summary>
    public Task<IReadOnlyList<IndexSnapshot>> ListAsync(CancellationToken ct) => snapshots.ListAsync(null, ct);

    /// <summary>Which partitions a snapshot is written to (FS §11): the ones tagged <see cref="BackupTag"/>
    /// whatever state they are in, else every active one. A partition that is switched off or unreachable is
    /// never a target — tagged or not, there is nothing there to write to.</summary>
    public static IReadOnlyList<Partition> Targets(IReadOnlyList<Partition> all)
    {
        ArgumentNullException.ThrowIfNull(all);

        var reachable = all
            .Where(p => p.State is not (PartitionState.Disabled or PartitionState.Unreachable))
            .ToList();

        var tagged = reachable.Where(p => p.Tags.Contains(BackupTag, StringComparer.Ordinal)).ToList();
        return tagged.Count > 0 ? tagged : [.. reachable.Where(p => p.State == PartitionState.Active)];
    }

    /// <summary>Exports the index and gzips it in one pass, then drops the uncompressed copy: the two
    /// together are twice the index's size on a disk the index also lives on.</summary>
    private async Task ExportAsync(string archive, CancellationToken ct)
    {
        Directory.CreateDirectory(WorkingDirectory);
        var exported = Path.ChangeExtension(archive, null);

        try
        {
            await exporter.ExportAsync(exported, ct).ConfigureAwait(false);

            await using var source = new FileStream(exported, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            await using var destination = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await using var gzip = new GZipStream(destination, CompressionLevel.Optimal);
            await source.CopyToAsync(gzip, ct).ConfigureAwait(false);
        }
        catch
        {
            Discard(archive);
            throw;
        }
        finally
        {
            Discard(exported);
        }
    }

    private async Task<IndexSnapshotResult> UploadAsync(
        JobContext ctx,
        string name,
        string archive,
        List<string> done,
        CancellationToken ct)
    {
        var size = new FileInfo(archive).Length;
        var targets = Targets(await partitions.GetAllAsync(ct).ConfigureAwait(false));
        var written = new List<string>(done);
        var deleted = 0;

        foreach (var partition in targets)
        {
            // The host's shutdown token, which leaves the job `running` to be resumed after the restart —
            // not the same thing as the cancel flag below (DS §8.9, IJobHandler).
            ct.ThrowIfCancellationRequested();

            if (done.Contains(partition.Id, StringComparer.Ordinal))
            {
                continue;
            }

            // Between items, so a cancel that arrived while the PREVIOUS partition failed (and therefore
            // wrote no checkpoint to read it) is still noticed before another copy goes up.
            if (await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false))
            {
                throw new OperationCanceledException($"index snapshot cancelled after {written.Count} partition(s)");
            }

            try
            {
                var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
                var providerRef = await PutAsync(adapter, name, archive, size, ct).ConfigureAwait(false);

                await snapshots.AddAsync(
                    new IndexSnapshot
                    {
                        Id = Id.New(Id.IndexSnapshot),
                        PartitionId = partition.Id,
                        Name = name,
                        ProviderRef = providerRef.Json,
                        Size = size,
                        CreatedAt = clock.UtcNow,
                    },
                    ct).ConfigureAwait(false);

                written.Add(partition.Id);
                done.Add(partition.Id);

                // Read BEFORE the checkpoint, for the reason DrainJob spells out: a checkpoint writes the
                // whole job row, so a cancel_requested that landed during this upload would be stamped back
                // to false by it and the request lost. Reading it here puts it on the row the write below is
                // about to save, which is what makes a cancel mid-upload take effect at the end of THIS
                // partition instead of never.
                var cancelled = await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false);

                // Checkpointed before retention, so a crash during the sweep resumes without re-uploading
                // what is already there.
                await ctx.CheckpointAsync(
                    new IndexSnapshotCheckpoint(name, [.. done]),
                    new JobProgress(written.Count, targets.Count, size * written.Count, size * targets.Count, partition.Name),
                    ct).ConfigureAwait(false);

                deleted += await ApplyRetentionAsync(adapter, partition, ct).ConfigureAwait(false);

                // This partition is finished — object, row, checkpoint and retention — so the job stops on a
                // whole item, never half of one.
                if (cancelled)
                {
                    throw new OperationCanceledException($"index snapshot cancelled after {written.Count} partition(s)");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Named by partition, never by config: a provider's credentials are in that config, and this
                // line goes to the log.
                log.LogWarning(ex, "Could not write the index snapshot to partition {PartitionName}", partition.Name);
            }
        }

        if (written.Count == 0)
        {
            throw new InvalidOperationException(
                targets.Count == 0
                    ? "No partition can hold an index snapshot: tag one 'index-backup', or make one active."
                    : $"The index snapshot reached none of the {targets.Count} partition(s) it was meant for.");
        }

        log.LogInformation(
            "Index snapshot {SnapshotName} ({SnapshotBytes} bytes) written to {PartitionCount} partition(s); {DeletedCount} older copies removed",
            name,
            size,
            written.Count,
            deleted);

        return new IndexSnapshotResult(name, size, written, deleted);
    }

    private static async Task<ProviderRef> PutAsync(
        IStorageAdapter adapter,
        string name,
        string archive,
        long size,
        CancellationToken ct)
    {
        await using var content = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var result = await adapter
            .PutAsync(IndexPaths.Snapshot(name), content, size, new PutOptions(ContentType: "application/gzip"), ct)
            .ConfigureAwait(false);

        return result.Ref;
    }

    /// <summary>Removes the copies beyond <c>index.snapshotsToKeep</c> on ONE partition, oldest first — the
    /// only delete this file makes (FS §7). The row outlives a failed delete on purpose: losing it would
    /// leave an object nothing knows about.</summary>
    private async Task<int> ApplyRetentionAsync(IStorageAdapter adapter, Partition partition, CancellationToken ct)
    {
        // A keep count of zero would delete the copy just written, which is not a retention policy but a
        // way to have no backups at all.
        var keep = Math.Max(1, settings.Current.Index.SnapshotsToKeep);
        var existing = await snapshots.ListAsync(partition.Id, ct).ConfigureAwait(false);
        var deleted = 0;

        foreach (var expired in existing.Skip(keep))
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await adapter.DeleteAsync(new ProviderRef(expired.ProviderRef), ct).ConfigureAwait(false);
                await snapshots.DeleteAsync(expired.Id, ct).ConfigureAwait(false);
                deleted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(
                    ex,
                    "Could not remove the expired index snapshot {SnapshotName} from partition {PartitionName}",
                    expired.Name,
                    partition.Name);
            }
        }

        return deleted;
    }

    private void Discard(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A working copy that cannot be removed is a disk-space problem for the next run to report, not
            // a reason to fail a snapshot that is already safely on the providers.
            log.LogWarning(ex, "Could not remove a local index snapshot working file");
        }
    }
}
