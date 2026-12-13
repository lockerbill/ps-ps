namespace Psps.Server.Hosting;

/// <summary>The headers every <c>/s/{token}</c> response carries (DS §9.4): the browser is told not to sniff
/// the type, not to run anything the body might contain and to download rather than render it, whatever the
/// status. The 200 names the file in its own <c>Content-Disposition</c>; every other answer (a 401, 404, 429,
/// 503 error envelope) gets a bare <c>attachment</c>.
///
/// <para><c>WWW-Authenticate</c> belongs here for the same reason: the 401 that needs it is thrown, not
/// returned, so the endpoint cannot set it before the exception handler writes.</para></summary>
internal static class ShareResponseHeaders
{
    /// <summary>FS §10. A realm, not a scheme the client can negotiate: the "credential" is the share's
    /// password, sent as <c>?p=</c> or as the bearer token.</summary>
    public const string Realm = "Bearer realm=\"psps-share\"";

    public static void Apply(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);

        var response = http.Response;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "sandbox";

        if (string.IsNullOrEmpty(response.Headers.ContentDisposition))
        {
            response.Headers.ContentDisposition = "attachment";
        }

        if (response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            response.Headers.WWWAuthenticate = Realm;
        }
    }
}

/// <summary>Puts <see cref="ShareResponseHeaders"/> on every response the share route produces — including
/// the ones it does NOT produce itself.
///
/// <para>It registers an <c>OnStarting</c> callback rather than setting the headers outright, because
/// <c>UseExceptionHandler</c> calls <c>Response.Clear()</c> before <see cref="PspsExceptionHandler"/> writes:
/// headers set here would be wiped, while a callback registered on the response feature survives and runs
/// against whatever is finally sent. The one response this cannot cover is a rate-limiter rejection, which
/// never reaches an endpoint filter at all — <see cref="ShareRateLimiting"/> applies the same headers there
/// itself.</para></summary>
internal sealed class ShareResponseHeadersFilter : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        http.Response.OnStarting(
            static state =>
            {
                ShareResponseHeaders.Apply((HttpContext)state);
                return Task.CompletedTask;
            },
            http);

        return next(context);
    }
}
