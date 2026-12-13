using Psps.Core.Abstractions.Index;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>POST /v1/index/snapshot</c> and <c>GET /v1/index/snapshots</c> (FS §11, §13). Both are admin:
/// a snapshot is a copy of the whole index — every path, key and credential the server holds — and the
/// listing says where those copies are.
///
/// <para>Taking one is a job: it reads the database and writes an object to every target partition, so it
/// answers <c>202</c> with the job row the way every other long-running operation does, and the job's
/// <c>result</c> carries the name a restore would ask for.</para></summary>
public static class IndexEndpoints
{
    public static IEndpointRouteBuilder MapIndexEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/index").WithTags("index").RequireAuthorization(ScopePolicies.Admin);

        group.MapPost("/snapshot", SnapshotAsync).WithName("StartIndexSnapshot");
        group.MapGet("/snapshots", ListSnapshotsAsync).WithName("ListIndexSnapshots");

        return app;
    }

    /// <summary>Enqueues the snapshot. Like the scheduled occurrence it declares no partitions and no locked
    /// prefixes (DS §8.9): it writes only under the reserved <c>.psps-index/</c> prefix, which no user path
    /// can name, so it never has to wait for a folder job — but it IS a singleton, so a second request while
    /// one is queued or running is <c>409 JobConflict</c>.</summary>
    private static async Task<IResult> SnapshotAsync(IndexSnapshotService snapshots, CancellationToken ct)
    {
        var job = await snapshots.EnqueueAsync(ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/jobs/{job.Id}", JobsEndpoints.ToJson(job));
    }

    private static async Task<IResult> ListSnapshotsAsync(
        IndexSnapshotService snapshots,
        IPartitionRepository partitions,
        CancellationToken ct)
    {
        var rows = await snapshots.ListAsync(ct).ConfigureAwait(false);

        // One lookup for the whole listing rather than one per row, and a partition that has since been
        // removed leaves its snapshots listed with no partition rather than dropping them.
        var byId = (await partitions.GetAllAsync(ct).ConfigureAwait(false))
            .ToDictionary(p => p.Id, StringComparer.Ordinal);

        return Results.Ok(rows
            .Select(row => new IndexSnapshotJson(
                row.Id,
                row.Name,
                byId.TryGetValue(row.PartitionId, out var partition)
                    ? new PartitionRefJson(partition.Id, partition.Name)
                    : null,
                row.Size,
                row.CreatedAt))
            .ToList());
    }
}
