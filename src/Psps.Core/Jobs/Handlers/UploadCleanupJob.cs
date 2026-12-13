using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The scheduled <c>upload-cleanup</c> (DS §4.1, §6.3), enqueued by <see cref="SchedulerService"/> on
/// <c>upload.cleanupSchedule</c>. Three sweeps, in this order:
///
/// <list type="number">
/// <item>every session whose <c>upload.sessionTtl</c> has run out is aborted
/// (<see cref="UploadSessionService.CleanupExpiredAsync"/>), which releases its reservation and discards its
/// temporary;</item>
/// <item>part-buffer directories whose <c>uploads</c> row is gone are removed
/// (<see cref="PartBufferService.CleanOrphansAsync"/>) — after step 1, so a session aborted just now has
/// already dropped its own directory;</item>
/// <item>and, per partition, any <c>.psps-upload-*</c> object older than the TTL that no <c>uploads</c> row
/// claims is deleted — the temporaries of a process that died between creating one and writing its row, which
/// nothing else would ever clean up.</item>
/// </list>
///
/// <para>Step 3 is the ONLY provider-delete this job performs, and it is FS §7's "discarding an upload
/// temporary" bullet: it goes through <see cref="TempObjectCleanup"/> like every other discard, matches on
/// the reserved <c>.psps-upload-</c> name prefix (which <see cref="VirtualPath"/> refuses, so no user file can
/// ever carry it), and requires BOTH an mtime older than the TTL and no owning row. An object whose provider
/// reports no mtime is left alone: "unknown age" is not "old".</para>
///
/// <para>A partition whose provider is unreachable is logged and skipped; the others are still swept, and the
/// job succeeds. Nothing here is per-item resumable, so it takes no checkpoint — a re-run from the top is
/// exactly as correct and just as cheap.</para></summary>
public sealed class UploadCleanupJob(
    UploadSessionService sessions,
    PartBufferService partBuffer,
    IPartitionRepository partitions,
    IUploadRepository uploads,
    IAdapterRegistry adapters,
    IPspsSettings settings,
    ILogger<UploadCleanupJob> log) : IJobHandler
{
    public string Kind => JobKinds.UploadCleanup;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var expired = await sessions.CleanupExpiredAsync(ct).ConfigureAwait(false);
        var orphans = await partBuffer.CleanOrphansAsync(ct).ConfigureAwait(false);
        var temporaries = await SweepTemporariesAsync(ctx.Now, ct).ConfigureAwait(false);

        // Everything this run disposed of, as one number: the sweeps are independent and none of them knows
        // its total before it has finished, so "done" only ever equals "total".
        var cleaned = expired + orphans + temporaries;
        await ctx.ProgressAsync(new JobProgress(cleaned, cleaned, 0, 0, null), ct).ConfigureAwait(false);

        log.LogInformation(
            "Upload cleanup aborted {ExpiredCount} expired sessions, removed {OrphanCount} orphaned part-buffer directories and deleted {TemporaryCount} abandoned upload temporaries",
            expired,
            orphans,
            temporaries);
    }

    private async Task<int> SweepTemporariesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - settings.Upload.SessionTtl;
        var deleted = 0;

        foreach (var partition in await partitions.GetAllAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                deleted += await SweepPartitionAsync(partition, cutoff, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreachable provider is not a reason to fail the job or to skip the other partitions.
                log.LogWarning(ex, "Could not sweep upload temporaries on partition {PartitionId}", partition.Id);
            }
        }

        return deleted;
    }

    private async Task<int> SweepPartitionAsync(Partition partition, DateTimeOffset cutoff, CancellationToken ct)
    {
        // Read AFTER the expired sessions have been cleaned up, so a session that just went away no longer
        // protects its temporary; and per partition, because two partitions can hold the same relative path.
        var referenced = (await uploads.ListByPartitionAsync(partition.Id, ct).ConfigureAwait(false))
            .Select(upload => upload.TempPath)
            .ToHashSet(StringComparer.Ordinal);

        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        // Collected before anything is deleted: not every provider tolerates a delete while its listing page
        // is still open.
        var stale = new List<ObjectInfo>();
        await foreach (var info in adapter.ListAsync(ProviderPath.Root, recursive: true, ct).ConfigureAwait(false))
        {
            if (IsAbandonedTemporary(info, referenced, cutoff))
            {
                stale.Add(info);
            }
        }

        var deleted = 0;
        foreach (var info in stale)
        {
            ct.ThrowIfCancellationRequested();

            if (await TempObjectCleanup.DeleteBestEffortAsync(adapter, info.Path).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        if (deleted > 0)
        {
            log.LogInformation(
                "Deleted {DeletedCount} abandoned upload temporaries on partition {PartitionId}",
                deleted,
                partition.Id);
        }

        return deleted;
    }

    private static bool IsAbandonedTemporary(ObjectInfo info, HashSet<string> referenced, DateTimeOffset cutoff) =>
        !info.IsFolder
        && info.Path.Name.StartsWith(TempObjectCleanup.NamePrefix, StringComparison.Ordinal)
        && info.Modified is { } modified
        && modified < cutoff
        && !referenced.Contains(info.Path.Value);
}
