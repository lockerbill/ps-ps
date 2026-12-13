using System.Globalization;

namespace Psps.Server.Api.S3;

/// <summary>The headers every S3 response carries, success or failure (DS §10.2): <c>x-amz-request-id</c>,
/// <c>x-amz-id-2</c>, <c>Date</c> and <c>Server: psps</c>. Applied by the router before anything else runs,
/// so an error written from the catch-all is as identifiable as a 200.</summary>
public static class S3Headers
{
    public const string RequestId = "x-amz-request-id";
    public const string Id2 = "x-amz-id-2";

    public static void Apply(HttpResponse response, string requestId)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.Headers[RequestId] = requestId;

        // S3's x-amz-id-2 is a second, longer opaque identifier meant for AWS support. We have exactly one
        // identifier worth having — the request id, which is also what the logs are keyed by — so it is
        // echoed here rather than a second value being minted that would correlate with nothing.
        response.Headers[Id2] = requestId;

        response.Headers.Date = DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture);
        response.Headers.Server = "psps";
    }
}
