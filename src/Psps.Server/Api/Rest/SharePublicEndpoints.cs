using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary>Endpoint metadata that marks the one public share route. Anything downstream that has to tell a
/// share request from a REST or S3 one reads THIS, never a path prefix (the same way <c>S3RouteMarker</c>
/// works, DS §10.2) — in particular <see cref="ShareRateLimiting"/>, which must leave every other route
/// alone.</summary>
internal sealed class ShareRouteMarker;

/// <summary>Marker type only, so <c>ILogger&lt;SharePublicEndpointsMarker&gt;</c> can be injected into this
/// static class's minimal-API handler.</summary>
internal sealed class SharePublicEndpointsMarker;

/// <summary>The public, unauthenticated <c>GET|HEAD /s/{token}</c> route (FS §10, DS §9.4). It streams one
/// file through the same <see cref="ContentStreaming"/> helpers <c>GET /v1/files/content</c> uses, so ranges,
/// conditionals and the length-before-the-first-byte rule cannot drift between the two.
///
/// <para>Everything this route does differently is a consequence of the caller being anonymous: the body is
/// always an attachment and never renders in a browser, every dead end answers the same <c>share not
/// found</c>, the log line names the share's id and never the token or the user's path, and a backend outage
/// is reported without naming which partition it is.</para></summary>
public static class SharePublicEndpoints
{
    private const string GoneMessage = "share not found";

    public static IEndpointRouteBuilder MapSharePublicEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapMethods("/s/{token}", [HttpMethods.Get, HttpMethods.Head], ServeAsync)
            .AllowAnonymous()
            .WithMetadata(new ShareRouteMarker())
            .AddEndpointFilter<ShareResponseHeadersFilter>()
            .WithTags("shares")
            .WithName("GetSharedContent");

        return app;
    }

    private static async Task<IResult> ServeAsync(
        HttpContext http,
        string token,
        ShareService shares,
        DownloadService download,
        ILogger<SharePublicEndpointsMarker> log,
        CancellationToken ct)
    {
        try
        {
            return await StreamAsync(http, token, shares, download, log, ct).ConfigureAwait(false);
        }
        catch (PartitionUnavailableException ex)
        {
            // FS §10: an operator disabling a partition, or a provider being unreachable, is a backend
            // outage and is answered honestly as one rather than disguised as a dead share — a real outage
            // has to stay debuggable. What the anonymous caller is NOT told is which partition: the reason
            // goes to the log against the request id it was given. (Only the message and details reach the
            // envelope, so re-throwing with the partition name attached leaks nothing.)
            log.LogWarning(ex, "A share could not be served for request {RequestId}", http.TraceIdentifier);
            throw new PartitionUnavailableException(ex.PartitionName, "storage unavailable");
        }
    }

    /// <summary>The order here is the contract (FS §10): resolve (which settles the token, the state and the
    /// password) → conditional → range → headers → HEAD → count the download → stream. The count is the last
    /// thing before the first byte and the first thing after every check, so a <c>HEAD</c> and a <c>304</c>
    /// never spend a permit and a body is never sent without one.</summary>
    private static async Task<IResult> StreamAsync(
        HttpContext http,
        string token,
        ShareService shares,
        DownloadService download,
        ILogger log,
        CancellationToken ct)
    {
        var access = await shares.ResolveAsync(token, ReadPassword(http.Request), ct).ConfigureAwait(false);
        var info = access.Info;
        var blob = info.Blob!;
        var size = blob.Size;

        if (ContentStreaming.IsNotModified(http.Request, blob.ETag, info.Node.Mtime))
        {
            http.Response.Headers.ETag = blob.ETag;
            http.Response.Headers.LastModified = ContentStreaming.FormatHttpDate(info.Node.Mtime);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (!ContentStreaming.TryResolveRange(http.Request, size, out var start, out var end, out var isPartial))
        {
            http.Response.Headers.ContentRange = $"bytes */{size}";
            return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        var length = end - start + 1;
        ContentStreaming.SetContentHeaders(http.Response, info, size, isPartial, start, end, length);
        http.Response.Headers.ContentDisposition = Attachment(info.Node.Name);

        if (HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = isPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            return Results.Empty;
        }

        if (!await shares.TryConsumeAsync(access.Share, ct).ConfigureAwait(false))
        {
            // The row stopped qualifying between the resolve and now — a concurrent download took the last
            // permit. That is the share being gone, and it reads exactly like every other way it can be.
            throw new NotFoundException(GoneMessage);
        }

        // The id, never the token: this line ends up in a file somebody else can read.
        log.LogInformation(
            "Served share {ShareId}, download {Downloads} of {MaxDownloads}",
            access.Share.Id,
            access.Share.Downloads,
            access.Share.MaxDownloads);

        var range = isPartial ? new ByteRange(start, end) : (ByteRange?)null;
        var result = await download.OpenAsync(info, range, ct).ConfigureAwait(false);
        await using (result.ConfigureAwait(false))
        {
            await ContentStreaming.CopyAsync(http, result, log, access.Share.Id, ct).ConfigureAwait(false);
        }

        return Results.Empty;
    }

    /// <summary>FS §10: <c>?p=&lt;password&gt;</c> or <c>Authorization: Bearer &lt;password&gt;</c>. The
    /// query parameter wins, because it is the one a shared link can carry.</summary>
    private static string? ReadPassword(HttpRequest request)
    {
        if (request.Query.TryGetValue("p", out var fromQuery) && !string.IsNullOrEmpty(fromQuery[0]))
        {
            return fromQuery[0];
        }

        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var value = authorization["Bearer ".Length..];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>DS §9.4: a shared body is always a download, never something a browser renders. Both forms
    /// of the name are sent — the ASCII fallback and the RFC 5987 <c>filename*</c> — so a non-ASCII name
    /// survives clients that only understand one of them.</summary>
    private static string Attachment(string fileName)
    {
        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(fileName);
        return disposition.ToString();
    }
}
