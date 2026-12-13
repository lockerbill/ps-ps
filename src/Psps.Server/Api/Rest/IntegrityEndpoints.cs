using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>POST /v1/integrity/scrub</c> and <c>GET /v1/integrity/issues</c> (FS §8.2, §13). Both are
/// admin: a scrub reads every object on every provider, and the issue list names the paths of files behind
/// the damage.
///
/// <para>Starting a scrub is a write in the only sense that matters here — it starts a long job — so it
/// answers <c>202</c> with the job row the way every other long-running operation does. Reading the issues is
/// a plain keyset-paged listing.</para></summary>
public static class IntegrityEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public static IEndpointRouteBuilder MapIntegrityEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/integrity").WithTags("integrity").RequireAuthorization(ScopePolicies.Admin);

        group.MapPost("/scrub", ScrubAsync).WithJsonBodySizeLimit().WithName("StartScrub");
        group.MapGet("/issues", ListIssuesAsync).WithName("ListIntegrityIssues");

        return app;
    }

    private static async Task<IResult> ScrubAsync(ScrubRequestJson? body, IntegrityService integrity, CancellationToken ct)
    {
        var job = await integrity
            .EnqueueScrubAsync(body?.Level, body?.Partition, body?.SamplePercent, ct)
            .ConfigureAwait(false);

        return Results.Accepted($"/v1/jobs/{job.Id}", JobsEndpoints.ToJson(job));
    }

    private static async Task<IResult> ListIssuesAsync(
        string? partition,
        string? cursor,
        int? limit,
        IntegrityService integrity,
        CancellationToken ct)
    {
        var effectiveCursor = string.IsNullOrEmpty(cursor) ? null : cursor;

        Page<IntegrityIssue> page;
        try
        {
            page = await integrity
                .ListIssuesAsync(
                    string.IsNullOrEmpty(partition) ? null : partition,
                    effectiveCursor,
                    Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit),
                    ct)
                .ConfigureAwait(false);
        }
        // The base64url decode of a cursor is the only FormatException this call can raise, and only when the
        // caller actually SENT one (the same guard TrashEndpoints takes).
        catch (FormatException) when (effectiveCursor is not null)
        {
            throw new ValidationException("invalid cursor");
        }

        return Results.Ok(new IntegrityIssuesJson([.. page.Items.Select(IntegrityIssueJson.From)], page.NextCursor));
    }
}
