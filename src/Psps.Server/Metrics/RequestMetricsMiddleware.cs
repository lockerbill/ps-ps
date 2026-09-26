using Microsoft.AspNetCore.Routing;
using Psps.Server.Api.Rest;
using Psps.Server.Api.S3;

namespace Psps.Server.Metrics;

/// <summary>The labels one request is counted under in <c>psps_requests_total</c>. Created by
/// <see cref="RequestMetricsMiddleware"/> before anything else runs, filled in by
/// <see cref="RequestMetricsMiddleware.UseRequestMetricsRouteLabel"/> once routing has chosen the endpoint,
/// and — for S3, whose one catch-all endpoint says nothing about the operation — refined by
/// <see cref="S3Router"/> once it has resolved the operation name. A feature rather than the endpoint itself,
/// because <c>UseExceptionHandler</c> clears the endpoint before the error response is written, and that
/// response still has to be counted under the route it came from.</summary>
public sealed class RequestMetricsFeature
{
    public const string ApiRest = "rest";
    public const string ApiS3 = "s3";
    public const string ApiShare = "share";

    /// <summary>A request no endpoint was chosen for: refused before routing (plain HTTP, an oversized
    /// body) or matched by nothing.</summary>
    public const string ApiNone = "none";

    public const string RouteUnmatched = "unmatched";

    /// <summary>An S3 request whose operation could not be resolved from its method and query.</summary>
    public const string RouteUnknownS3Operation = "unknown";

    public string Api { get; set; } = ApiNone;

    public string Route { get; set; } = RouteUnmatched;
}

/// <summary>Counts every answered request as <c>psps_requests_total{api,route,status}</c> (DS §13). It sits
/// just inside request logging, outside the exception handler and the transport guard, so every status the
/// client can see is counted — including a 403 for plain HTTP, a 413, and an exception mapped to 500.
///
/// <para>The count is taken when the response STARTS, which is when its status is final and before the
/// client can have read a byte of it — a client that reads the response and then scrapes always sees its own
/// request counted. A request whose response never started (the client went away first) is counted when the
/// pipeline unwinds, with whatever status it had; one that escaped every handler is counted as 500.</para>
///
/// <para>The <c>route</c> label is never the request path: it is the endpoint's route TEMPLATE
/// (<c>/v1/files/content</c>, <c>/s/{token}</c>) or the S3 operation NAME (<c>PutObject</c>), so a key, a
/// path in <c>?path=</c> or a share token can never become a label value, and the set of label values stays
/// bounded by the routes the server maps.</para></summary>
public sealed class RequestMetricsMiddleware(RequestDelegate next, PrometheusPspsMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var feature = new RequestMetricsFeature();
        context.Features.Set(feature);

        var recorded = 0;
        void Record(int status)
        {
            if (Interlocked.Exchange(ref recorded, 1) == 0)
            {
                metrics.RecordRequest(feature.Api, feature.Route, status);
            }
        }

        context.Response.OnStarting(() =>
        {
            Record(context.Response.StatusCode);
            return Task.CompletedTask;
        });

        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch
        {
            Record(context.Response.HasStarted ? context.Response.StatusCode : StatusCodes.Status500InternalServerError);
            throw;
        }

        Record(context.Response.StatusCode);
    }

    /// <summary>Labels the request from the endpoint routing chose. Must run after <c>UseRouting</c>.</summary>
    public static IApplicationBuilder UseRequestMetricsRouteLabel(IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use((context, nextMiddleware) =>
        {
            if (context.Features.Get<RequestMetricsFeature>() is { } feature)
            {
                Label(feature, context.GetEndpoint());
            }

            return nextMiddleware(context);
        });
    }

    internal static void Label(RequestMetricsFeature feature, Endpoint? endpoint)
    {
        if (endpoint is null)
        {
            return;
        }

        if (endpoint.Metadata.GetMetadata<S3RouteMarker>() is not null)
        {
            feature.Api = RequestMetricsFeature.ApiS3;
            feature.Route = RequestMetricsFeature.RouteUnknownS3Operation;
            return;
        }

        if (endpoint is not RouteEndpoint route || route.RoutePattern.RawText is not { } template)
        {
            // Routing's own 405 endpoint, and anything else that is not a mapped route: nothing was matched.
            return;
        }

        feature.Api = endpoint.Metadata.GetMetadata<ShareRouteMarker>() is not null
            ? RequestMetricsFeature.ApiShare
            : RequestMetricsFeature.ApiRest;
        feature.Route = template;
    }
}
