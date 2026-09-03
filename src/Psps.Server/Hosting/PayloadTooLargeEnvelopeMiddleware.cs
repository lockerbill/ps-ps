using Psps.Server.Api.Json;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>Fills in the FS §15 error envelope for a specific ASP.NET Core framework behaviour: when a
/// minimal-API JSON-body parameter exceeds an endpoint's <c>IRequestSizeLimitMetadata</c> cap (see
/// <c>EndpointFilterExtensions.WithJsonBodySizeLimit</c>), the framework's own generated body-binding code
/// catches the resulting <see cref="Microsoft.AspNetCore.Http.BadHttpRequestException"/> ITSELF, sets
/// <c>Response.StatusCode = 413</c> directly, and returns — without ever rethrowing it up through the
/// pipeline. <see cref="PspsExceptionHandler"/> is therefore never invoked for this specific path (confirmed
/// empirically: both a declared-Content-Length request, rejected before the body is even read, and a chunked
/// request, rejected mid-stream, land here with a bare 413 and no body), so without this middleware such a
/// response would carry no envelope at all.
///
/// Must wrap the ENTIRE downstream pipeline (registered right after request-id/request-logging, before
/// routing ever runs) so it observes the final response status after routing and endpoint execution have
/// completed. The <c>HasStarted</c> check makes it a safe no-op whenever a body was already written for this
/// status by something else (e.g. a 413 that DID propagate as an exception and was mapped by
/// <see cref="PspsExceptionHandler"/> already, or any future 413 from Kestrel body-size enforcement that
/// commits its own bytes) — it only ever fills in a genuinely empty response.</summary>
public sealed class PayloadTooLargeEnvelopeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await next(context).ConfigureAwait(false);

        if (context.Response.StatusCode != StatusCodes.Status413PayloadTooLarge || context.Response.HasStarted)
        {
            return;
        }

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers[RequestIdMiddleware.HeaderName] = context.TraceIdentifier;

        var body = new ErrorEnvelopeJson(new ErrorBodyJson(
            "PayloadTooLarge",
            "request body exceeds the endpoint's size limit",
            null,
            context.TraceIdentifier));
        await context.Response.WriteAsJsonAsync(body, PspsJsonOptions.Web, context.RequestAborted).ConfigureAwait(false);
    }
}
