using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>index-snapshot</c> job (FS §11, DS §8.8, §8.9): the job-shaped wrapper around
/// <see cref="IndexSnapshotService.CreateAsync"/>, which owns the export, the uploads, the checkpoint and the
/// retention sweep.
///
/// <para>What the handler adds is the REPORT. The snapshot's name is the one thing an operator must be able
/// to read back afterwards — it is what <c>psps index restore --snapshot</c> takes — so it is published as
/// the job's <c>result</c> rather than only being logged.</para></summary>
public sealed class IndexSnapshotJob(IndexSnapshotService snapshots) : IJobHandler
{
    public string Kind => JobKinds.IndexSnapshot;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        ctx.SetResult(await snapshots.CreateAsync(ctx, ct).ConfigureAwait(false));
    }
}
