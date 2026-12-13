using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }))
            .AllowAnonymous()
            .WithName("Healthz")
            .WithTags("health");

        app.MapGet("/readyz", (ReadinessState readiness) => readiness.Ready
                ? Results.Ok(new { status = "ready" })
                : Results.Json(new { status = "starting" }, statusCode: StatusCodes.Status503ServiceUnavailable))
            .AllowAnonymous()
            .WithName("Readyz")
            .WithTags("health");

        return app;
    }
}
