using Microsoft.Extensions.Logging;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The scheduled <c>trash-purge</c> (FS §7, DS §8.9): purge every trash entry older than
/// <c>trash.retention</c>. Enqueued by <see cref="SchedulerService"/> on <c>trash.purgeSchedule</c>, and by
/// hand through <c>POST /v1/jobs</c> is not a thing — the only other way to purge is the trash API's own
/// immediate endpoints.
///
/// <para>The paging, the per-entry isolation (one provider refusing a delete must not stop the rest) and the
/// retention lookup all live in <see cref="TrashService.PurgeExpiredAsync"/>; this handler is the job-shaped
/// wrapper around it. Progress is therefore reported once, at the end: the service purges entries in pages
/// and does not know the total up front, so a running count would be a lie about how much is left.</para></summary>
public sealed class TrashPurgeJob(TrashService trash, ILogger<TrashPurgeJob> log) : IJobHandler
{
    public string Kind => JobKinds.TrashPurge;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var summary = await trash.PurgeExpiredAsync(ct).ConfigureAwait(false);

        // `total` is everything the sweep could have removed; `done` is what actually went. The difference is
        // the entries skipped because a job holds the live path their object would have been promoted onto —
        // still in the trash, and purged by the next sweep.
        await ctx.ProgressAsync(
            new JobProgress(summary.Purged, summary.Purged + summary.Skipped, 0, 0, null),
            ct).ConfigureAwait(false);
        log.LogInformation(
            "The scheduled trash purge removed {PurgedCount} entries and skipped {SkippedCount}",
            summary.Purged,
            summary.Skipped);
    }
}
