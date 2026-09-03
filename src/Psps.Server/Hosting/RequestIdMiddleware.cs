using Microsoft.Extensions.Primitives;
using Psps.Core.Ids;
using Serilog.Context;

namespace Psps.Server.Hosting;

/// <summary>First middleware in the pipeline (FS §15: "every response carries X-Request-Id"). Honours an
/// incoming <c>X-Request-Id</c> when it looks like a token (1-128 chars of <c>[A-Za-z0-9._-]</c>), else mints
/// a ULID; always echoes it back and pushes it into the Serilog <see cref="LogContext"/> for the duration of
/// the request so every log line, including <c>UseSerilogRequestLogging</c>'s own, carries it.</summary>
public sealed class RequestIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Request-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var requestId = ResolveRequestId(context.Request.Headers[HeaderName]);
        context.TraceIdentifier = requestId;
        context.Response.Headers[HeaderName] = requestId;

        using (LogContext.PushProperty("RequestId", requestId))
        {
            await next(context).ConfigureAwait(false);
        }
    }

    private static string ResolveRequestId(StringValues incoming)
    {
        var value = incoming.Count > 0 ? incoming[0] : null;
        return IsValid(value) ? value! : Ulid.NewString();
    }

    private static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
