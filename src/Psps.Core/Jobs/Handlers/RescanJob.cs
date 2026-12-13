using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>rescan</c> job (FS §4.4, §11, DS §8.8): the job-shaped wrapper around
/// <see cref="RescanService.RunAsync"/>, which owns the walk, the checkpoints, the cancel poll and the
/// report.
///
/// <para>There is nothing else for a handler to add here. The report is published by the service itself,
/// because a rescan revises it as it goes and the last revision is what the job's <c>result</c> must
/// carry.</para></summary>
public sealed class RescanJob(RescanService rescans) : IJobHandler
{
    public string Kind => JobKinds.Rescan;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<RescanParams>()
            ?? throw new InvalidOperationException("rescan has no parameters");

        await rescans.RunAsync(ctx, parameters, ct).ConfigureAwait(false);
    }
}
