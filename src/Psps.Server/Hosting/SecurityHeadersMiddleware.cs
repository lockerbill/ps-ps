namespace Psps.Server.Hosting;

/// <summary>The security headers every response carries, whatever produced it (DS §9.4, M11.7):
/// <c>X-Content-Type-Options: nosniff</c> and <c>Referrer-Policy: no-referrer</c> on REST, S3, health and error
/// answers alike, and <c>Cache-Control: no-store</c> on a JSON error envelope, so a proxy or browser never
/// keeps an answer that may name a path the caller was refused.
///
/// <para>Registered right after <see cref="RequestIdMiddleware"/>, so it wraps everything that can answer a
/// request. Like <see cref="ShareResponseHeadersFilter"/>, it registers a <c>Response.OnStarting</c> callback
/// instead of setting the headers outright: <c>UseExceptionHandler</c> calls <c>Response.Clear()</c> before
/// <see cref="PspsExceptionHandler"/> writes, and a callback survives that where a header would not.
/// Callbacks run last-registered first, so the share route's stricter set is already in place when this one
/// runs; nothing here overwrites a header another layer chose.</para>
///
/// <para>Deliberately absent: <c>Strict-Transport-Security</c>. The server speaks plain HTTP behind the TLS
/// proxy (Caddy sends HSTS, DS §12), and an HSTS header on a plain-HTTP answer is meaningless at best. The
/// <c>Server</c> banner is switched off in Kestrel itself (<c>AddServerHeader = false</c>), not here.</para></summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public const string ReferrerPolicy = "Referrer-Policy";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.OnStarting(
            static state =>
            {
                Apply(((HttpContext)state).Response);
                return Task.CompletedTask;
            },
            context);

        return next(context);
    }

    private static void Apply(HttpResponse response)
    {
        var headers = response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers[ReferrerPolicy] = "no-referrer";

        if (response.StatusCode >= StatusCodes.Status400BadRequest && IsJson(response.ContentType))
        {
            headers.CacheControl = "no-store";
        }
    }

    private static bool IsJson(string? contentType) =>
        contentType is not null &&
        (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
         contentType.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase));
}
