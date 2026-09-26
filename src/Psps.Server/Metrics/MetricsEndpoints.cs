using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Server.Hosting;

namespace Psps.Server.Metrics;

/// <summary><c>GET /metrics</c> (DS §13, FS §13): the Prometheus text exposition, format 0.0.4, of the seven
/// DS §13 families. The gauges are refreshed (at most every five seconds) before the registry is written out.
///
/// <para>It needs an API key of at least <c>ro</c> scope, because partition names and free space are operator
/// data (ADR-0028); <c>metrics.allowAnonymous=true</c> opens it to anyone who can reach it. A bearer token is
/// what Prometheus's own <c>authorization</c> scrape setting sends, so a scraper needs nothing special.</para>
///
/// <para>Not a bucket: <c>metrics</c> is a reserved volume name (ADR-0010), and this route only claims
/// <c>GET</c>, so every other method on <c>/metrics</c> still reaches the S3 surface and is answered there
/// (<c>CreateBucket metrics</c> is <c>InvalidBucketName</c>).</para></summary>
public static class MetricsEndpoints
{
    /// <summary>The authorization policy behind <c>GET /metrics</c>: <see cref="MetricsAccessRequirement"/>.</summary>
    public const string PolicyName = "metrics";

    public static IEndpointRouteBuilder MapMetricsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/metrics", ScrapeAsync)
            .RequireAuthorization(PolicyName)
            .WithName("GetMetrics")
            .ExcludeFromDescription();

        return app;
    }

    public static AuthorizationOptions AddMetricsPolicy(this AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AddPolicy(PolicyName, policy => policy.AddRequirements(new MetricsAccessRequirement()));
        return options;
    }

    private static async Task ScrapeAsync(
        HttpContext http,
        PrometheusPspsMetrics metrics,
        StateGaugesCollector gauges,
        CancellationToken ct)
    {
        await gauges.RefreshAsync(ct).ConfigureAwait(false);

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = PrometheusPspsMetrics.ContentType;
        await metrics.Registry.CollectAndExportAsTextAsync(http.Response.Body, ct).ConfigureAwait(false);
    }
}

/// <summary>Satisfied by any API key of <c>ro</c> scope or above, or by anyone at all when
/// <c>metrics.allowAnonymous</c> is set (FS §18). Deliberately not <c>RequireAuthenticatedUser</c>: with
/// anonymous access on, a request without a key must pass, and without it an anonymous caller fails here and
/// is answered 401 by <see cref="ForbiddenResultHandler"/> like every other unauthenticated request.</summary>
public sealed class MetricsAccessRequirement : IAuthorizationRequirement;

public sealed class MetricsAccessHandler(IOptionsMonitor<PspsOptions> options) : AuthorizationHandler<MetricsAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MetricsAccessRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        var scope = context.User.FindFirst(PspsClaimTypes.Scope)?.Value;
        if (options.CurrentValue.Metrics.AllowAnonymous ||
            (ScopeText.TryParse(scope, out var parsed) && parsed >= ApiScope.Ro))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
