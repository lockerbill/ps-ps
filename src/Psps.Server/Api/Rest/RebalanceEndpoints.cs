using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Services.Rebalance;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>POST /v1/rebalance/plan</c>, <c>GET /v1/rebalance/plans/{id}</c> and
/// <c>POST /v1/rebalance/apply</c> (FS §9, §13). All three are admin: a rebalance moves other people's bytes
/// between providers.
///
/// <para>Planning is a READ — it answers <c>200</c> with the moves it would make, whether or not the plan was
/// stored — and applying is the write, which answers <c>202</c> with the job the same way every other
/// long-running operation does.</para></summary>
public static class RebalanceEndpoints
{
    public static IEndpointRouteBuilder MapRebalanceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/rebalance").WithTags("rebalance").RequireAuthorization(ScopePolicies.Admin);

        group.MapPost("/plan", PlanAsync).WithJsonBodySizeLimit().WithName("PlanRebalance");
        group.MapGet("/plans/{id}", GetPlanAsync).WithName("GetRebalancePlan");
        group.MapPost("/apply", ApplyAsync).WithJsonBodySizeLimit().WithName("ApplyRebalance");

        return app;
    }

    private static async Task<IResult> PlanAsync(RebalancePlanRequest? body, RebalanceService rebalance, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(body?.Mode))
        {
            throw new ValidationException($"'mode' is required ('{RebalanceModes.Rules}' or '{RebalanceModes.Even}').");
        }

        var plan = await rebalance.PlanAsync(body.Mode, body.DryRun ?? false, ct).ConfigureAwait(false);
        return Results.Ok(ToJson(plan));
    }

    private static async Task<IResult> GetPlanAsync(string id, RebalanceService rebalance, CancellationToken ct) =>
        Results.Ok(ToJson(await rebalance.GetPlanAsync(id, ct).ConfigureAwait(false)));

    private static async Task<IResult> ApplyAsync(RebalanceApplyRequest? body, RebalanceService rebalance, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(body?.PlanId))
        {
            throw new ValidationException("'planId' is required.");
        }

        var job = await rebalance.ApplyAsync(body.PlanId, ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/jobs/{job.Id}", JobsEndpoints.ToJson(job));
    }

    private static RebalancePlanJson ToJson(RebalancePlanView plan) => new(
        plan.Id,
        plan.Mode,
        [.. plan.Moves.Select(m => new RebalanceMoveJson(m.BlobId, m.From, m.To, m.Size))],
        plan.EstimatedBytes,
        plan.ExpiresAt,
        plan.AppliedJobId);
}
