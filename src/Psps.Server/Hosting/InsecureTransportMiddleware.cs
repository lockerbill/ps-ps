using System.Net;
using Microsoft.Extensions.Options;
using Psps.Core.Options;
using Psps.Server.Api.Json;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>Rejects plain-HTTP requests from untrusted sources (FS §12.4, DS §9.4) unless
/// <c>server.allowInsecure</c> is set. Runs before <c>UseForwardedHeaders</c>, so <c>Request.Scheme</c> and
/// <c>Connection.RemoteIpAddress</c> here are always the raw TCP-level values — a reverse proxy is recognised
/// by its own (direct) peer IP being listed in <c>server.trustedProxies</c>, and an
/// <c>X-Forwarded-Proto: https</c> header is honoured only when it comes from that same trusted peer.</summary>
public sealed class InsecureTransportMiddleware(RequestDelegate next, IOptionsMonitor<PspsOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (IsRejected(context, options.CurrentValue.Server))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers[RequestIdMiddleware.HeaderName] = context.TraceIdentifier;

            var body = new ErrorEnvelopeJson(new ErrorBodyJson(
                "Forbidden",
                "plain HTTP is not allowed; put ps-ps behind a TLS proxy or set server.allowInsecure",
                null,
                context.TraceIdentifier));
            await context.Response.WriteAsJsonAsync(body, PspsJsonOptions.Web, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static bool IsRejected(HttpContext context, ServerOptions server)
    {
        if (server.AllowInsecure || !string.Equals(context.Request.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is not null && IPAddress.IsLoopback(remoteIp))
        {
            return false;
        }

        // Forwarded headers (and the connection they describe) are only ever honoured from a trusted peer
        // (DS §9.4) — an untrusted peer's X-Forwarded-Proto cannot legitimately vouch for the connection, so
        // reaching here with a non-loopback, non-trusted-proxy plain-HTTP peer is always a reject.
        return remoteIp is null || !IsTrustedProxy(remoteIp, server.TrustedProxies);
    }

    private static bool IsTrustedProxy(IPAddress remoteIp, IReadOnlyList<string> trustedProxies)
    {
        foreach (var candidate in trustedProxies)
        {
            if (IPAddress.TryParse(candidate, out var parsed) && parsed.Equals(remoteIp))
            {
                return true;
            }
        }

        return false;
    }
}
