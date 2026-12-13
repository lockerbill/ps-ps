using System.Text.Json;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>GET /v1/jobs</c>, <c>GET /v1/jobs/{id}</c> (ro), <c>POST /v1/jobs/{id}/cancel</c> and
/// <c>POST /v1/jobs/{id}/requeue</c> (admin) — FS §13, §16. Cancelling stops work someone else asked for and
/// re-queueing starts work again, so both are admin operations; reading the queue is not.</summary>
public static class JobsEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    /// <summary><c>progress_json</c> is written by <c>JobContext</c> with the serializer's default (PascalCase)
    /// names; web options read it back case-insensitively, and the wire shape is <see cref="JobProgressJson"/>
    /// rather than this type either way.</summary>
    private static readonly JsonSerializerOptions ProgressJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonElement EmptyObject = JsonSerializer.Deserialize<JsonElement>("{}");

    public static IEndpointRouteBuilder MapJobsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/jobs").WithTags("jobs");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("ListJobs");
        group.MapGet("/{id}", GetAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("GetJob");
        group.MapPost("/{id}/cancel", CancelAsync).RequireAuthorization(ScopePolicies.Admin).WithName("CancelJob");
        group.MapPost("/{id}/requeue", RequeueAsync).RequireAuthorization(ScopePolicies.Admin).WithName("RequeueJob");

        return app;
    }

    private static async Task<IResult> ListAsync(
        string? status,
        string? kind,
        string? cursor,
        int? limit,
        JobService jobs,
        CancellationToken ct)
    {
        var effectiveLimit = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        Page<Job> page;
        try
        {
            page = await jobs.ListAsync(status, kind, cursor, effectiveLimit, ct).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            throw new ValidationException("invalid cursor");
        }

        return Results.Ok(new JobListJson([.. page.Items.Select(ToJson)], page.NextCursor));
    }

    private static async Task<IResult> GetAsync(string id, JobService jobs, CancellationToken ct) =>
        Results.Ok(ToJson(await jobs.GetAsync(id, ct).ConfigureAwait(false)));

    private static async Task<IResult> CancelAsync(string id, JobService jobs, CancellationToken ct) =>
        Results.Ok(ToJson(await jobs.CancelAsync(id, ct).ConfigureAwait(false)));

    /// <summary><c>202 Accepted</c> with the job's own location, not <c>200</c>: a requeue hands work back to
    /// the runner exactly like the enqueue that created the job, and the body is the queued row rather than a
    /// finished result. Same shape as every other endpoint that starts a job (FS §13).</summary>
    private static async Task<IResult> RequeueAsync(string id, JobService jobs, CancellationToken ct)
    {
        var job = await jobs.RequeueAsync(id, ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/jobs/{job.Id}", ToJson(job));
    }

    /// <summary>The FS §13 job row. <c>params</c> goes out as the raw JSON the enqueuer stored — job
    /// parameters are paths, ids and counts, never secrets — and <c>progress</c> stays null until the handler
    /// takes its first checkpoint. <c>result</c> is the same pass-through for what a succeeded handler
    /// reported, and stays null for every job that has not succeeded.</summary>
    internal static JobJson ToJson(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);

        return new JobJson(
            job.Id,
            job.Kind,
            job.Status,
            ReadProgress(job.ProgressJson),
            ReadElement(job.ParamsJson),
            ReadOptionalElement(job.ResultJson),
            job.Error,
            job.CreatedAt,
            job.StartedAt,
            job.FinishedAt,
            job.CancelRequested);
    }

    private static JobProgressJson? ReadProgress(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            var progress = JsonSerializer.Deserialize<JobProgress>(json, ProgressJsonOptions);
            return progress is null
                ? null
                : new JobProgressJson(progress.Done, progress.Total, progress.BytesDone, progress.BytesTotal, progress.CurrentItem);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>result_json</c> as an element, or null when the job never set one. An unreadable result
    /// reports null rather than an empty object: unlike <c>params</c>, "no result" is a real, expected
    /// state.</summary>
    private static JsonElement? ReadOptionalElement(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The stored <c>params_json</c> as a detached element. A row whose JSON is unreadable reports an
    /// empty object rather than a default <see cref="JsonElement"/>, which would throw on serialisation and
    /// turn one bad row into a 500 for the whole listing.</summary>
    private static JsonElement ReadElement(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return EmptyObject;
        }
    }
}
