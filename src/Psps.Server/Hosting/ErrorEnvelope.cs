using Psps.Server.Api.Json;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>Writes the FS §15 error envelope from the places that answer a request WITHOUT throwing, and so
/// never reach <see cref="PspsExceptionHandler"/>: the 413 that ASP.NET Core fills in itself
/// (<see cref="PayloadTooLargeEnvelopeMiddleware"/>) and the rate limiter's rejection
/// (<see cref="ShareRateLimiting"/>). One writer, so those answers cannot drift from the shape every other
/// error has.</summary>
internal static class ErrorEnvelope
{
    public static Task WriteAsync(HttpContext http, int status, string code, string message)
    {
        ArgumentNullException.ThrowIfNull(http);

        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json; charset=utf-8";
        http.Response.Headers[RequestIdMiddleware.HeaderName] = http.TraceIdentifier;

        var body = new ErrorEnvelopeJson(new ErrorBodyJson(code, message, null, http.TraceIdentifier));
        return http.Response.WriteAsJsonAsync(body, PspsJsonOptions.Web, http.RequestAborted);
    }
}
