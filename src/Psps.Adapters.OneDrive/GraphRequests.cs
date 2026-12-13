using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Psps.Adapters.OneDrive;

/// <summary>Builds the Microsoft Graph requests the adapter sends, and the few values that have to be
/// spelled Graph's way. The mirror image of <see cref="GraphJson"/>, which reads what comes back, and the
/// counterpart of the Drive adapter's <c>GoogleDriveQueries</c>: keeping the wire shaping in one place is
/// what stops a header or a timestamp format being spelled two ways in two operations.</summary>
internal static class GraphRequests
{
    /// <summary>A request whose body is a JSON document — every <c>PATCH</c> and every <c>POST</c> the
    /// adapter makes.</summary>
    public static HttpRequestMessage Json(HttpMethod method, string url, JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new HttpRequestMessage(method, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>The simple-upload <c>PUT</c>. The length is declared out of band because the body is not
    /// seekable — nothing downstream could measure it, and without a length the request would go out
    /// chunked, which Graph's simple upload does not accept.</summary>
    public static HttpRequestMessage Upload(string url, Stream body, long length, string? contentType)
    {
        var content = new StreamContent(body)
        {
            Headers = { ContentLength = length },
        };

        // A caller's content type is data: a malformed one must not throw out of an adapter, so it falls
        // back to the default rather than failing an upload Graph would have accepted.
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(
            string.IsNullOrEmpty(contentType) ? OneDriveLimits.DefaultFileMime : contentType, out var parsed)
            ? parsed
            : new MediaTypeHeaderValue(OneDriveLimits.DefaultFileMime);

        return new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
    }

    /// <summary>Puts the caller's window on a request, if there is one. Used twice per ranged read: once on
    /// the Graph call and once on the redirect it is followed by, which must ask for the same bytes.</summary>
    public static HttpRequestMessage Ranged(HttpRequestMessage request, Psps.Core.Abstractions.Storage.ByteRange? range)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (range is { } window)
        {
            request.Headers.Range = new RangeHeaderValue(window.Start, window.End);
        }

        return request;
    }

    /// <summary>Whether a response is a redirect the adapter has to follow itself. All five are listed
    /// rather than just <c>302</c>: Graph documents a <c>302</c> for <c>/content</c>, but a front door or a
    /// tenant redirector may answer with any of them, and following one is the same work.</summary>
    public static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    /// <summary>Graph accepts RFC 3339; a local offset is normalised to UTC so two ps-ps instances in
    /// different time zones stamp the same object identically.</summary>
    public static string Rfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Releases every response a failed or finished read was holding. Each one owns a connection
    /// until it is disposed, and a ranged read through a redirect holds two.</summary>
    public static void DisposeAll(IEnumerable<HttpResponseMessage> responses)
    {
        ArgumentNullException.ThrowIfNull(responses);

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }
}
