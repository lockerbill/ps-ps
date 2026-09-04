using System.Net;
using System.Text.Json;

namespace Psps.Client;

/// <summary>Thrown by every <see cref="PspsClient"/> method for a non-2xx response. <see cref="Code"/> is the
/// FS §15 error code parsed from the response envelope, or <c>"Http&lt;status&gt;"</c> when the body is not an
/// envelope (e.g. a proxy error page).</summary>
public sealed class PspsApiException(HttpStatusCode status, string code, string message, JsonElement? details, string? requestId)
    : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public string Code { get; } = code;

    public JsonElement? Details { get; } = details;

    public string? RequestId { get; } = requestId;
}
