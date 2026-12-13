namespace Psps.Server.Api.S3;

/// <summary>Marks the one endpoint the S3 surface is served from. Anything that has to tell an S3 request
/// apart from a REST one — request logging, and any future middleware that must not touch S3 bodies — looks
/// for this in the endpoint metadata rather than pattern-matching the path.</summary>
public sealed class S3RouteMarker;

/// <summary>Maps the S3 surface: one catch-all endpoint for <c>/{bucket}/{key}</c> and one for <c>/</c>
/// (DS §10.2). It is mapped after every REST route, so the literal <c>/v1/…</c>, <c>/s/…</c> and health
/// routes always win — and a <c>/v1</c>-shaped path with no REST route behind it falls through to here and
/// is answered in XML, because a bucket may not be called <c>v1</c> (ADR-0010).</summary>
public static class S3Endpoints
{
    private static readonly string[] Methods = [HttpMethods.Get, HttpMethods.Put, HttpMethods.Post, HttpMethods.Delete, HttpMethods.Head];

    public static IEndpointRouteBuilder MapS3Endpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // AllowAnonymous: the S3 surface authenticates with SigV4 inside the router, never with the bearer
        // scheme UseAuthorization would apply, and an unsigned request has to come out as an XML
        // AccessDenied rather than the REST JSON envelope ForbiddenResultHandler writes.
        app.MapMethods("/{bucket}/{**key}", Methods, (HttpContext http, S3Router router) => router.HandleAsync(http))
            .AllowAnonymous()
            .WithMetadata(new S3RouteMarker())
            .ExcludeFromDescription();

        app.MapMethods("/", Methods, (HttpContext http, S3Router router) => router.HandleAsync(http))
            .AllowAnonymous()
            .WithMetadata(new S3RouteMarker())
            .ExcludeFromDescription();

        return app;
    }
}
