using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Security;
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
        IPspsMetrics metrics,
        ILogger<SharePublicEndpointsMarker> log,
        CancellationToken ct)
    {
        try
        {
            return await StreamAsync(http, token, shares, download, metrics, log, ct).ConfigureAwait(false);
        }
        catch (PspsException ex) when (IsDeadEnd(ex))
        {
            if (ex is PartitionUnavailableException partitionUnavailable)
            {
                // FS §10: an operator disabling a partition, or a provider being unreachable, is a backend
                // outage and is answered honestly as one rather than disguised as a dead share — a real
                // outage has to stay debuggable. What the anonymous caller is NOT told is which partition:
                // the reason goes to the log against the request id it was given. (Only the message and
                // details reach the envelope, so re-throwing with the partition name attached leaks nothing.)
                log.LogWarning(ex, "A share could not be served for request {RequestId}", http.TraceIdentifier);
                throw new PartitionUnavailableException(partitionUnavailable.PartitionName, "storage unavailable");
            }

            // BlobNotFoundException (the node's blob row is gone) and NotFoundException (its partition row
            // is gone) are index inconsistencies a live share should never hit outside a race — but when one
            // does, its message names the blob or partition id, which is the same distinguisher-to-an-
            // anonymous-caller problem every other dead end in this route was built to avoid. Answered the
            // same uniform way, not re-thrown as-is.
            throw new NotFoundException(GoneMessage);
        }
    }

    /// <summary>The dead ends this catch turns into the route's one answer — a 503 stripped of the partition
    /// name, or the uniform 404 — as opposed to <see cref="RateLimitedException"/> or anything else a caller
    /// further up still needs to see as itself.</summary>
    private static bool IsDeadEnd(PspsException ex) =>
        ex is PartitionUnavailableException or BlobNotFoundException or NotFoundException;

    /// <summary>The order here is the contract (FS §10): resolve (which settles the token, the state and the
    /// password) → conditional → range → headers → HEAD → open → count the download → stream. The count is
    /// the last thing before the first byte and comes after every check, so a <c>HEAD</c> and a <c>304</c>
    /// never spend a permit, a body is never sent without one, and a backend that fails to open costs the
    /// caller a <c>502</c>/<c>503</c> rather than the share.</summary>
    private static async Task<IResult> StreamAsync(
        HttpContext http,
        string token,
        ShareService shares,
        DownloadService download,
        IPspsMetrics metrics,
        ILogger log,
        CancellationToken ct)
    {
        var access = await shares.ResolveAsync(token, ReadPassword(http.Request), ct).ConfigureAwait(false);
        var info = access.Info;
        var blob = info.Blob!;
        var size = blob.Size;

        var shortCircuit = ContentStreaming.TryShortCircuit(
            http.Response, http.Request, blob.ETag, info.Node.Mtime, size, out var start, out var end, out var isPartial);
        if (shortCircuit is not null)
        {
            return shortCircuit;
        }

        var length = end - start + 1;

        // includePspsHeaders: false — no X-Psps-Partition and no X-Psps-Sha256. Both are operator metadata,
        // and the partition name is exactly what the 503 below refuses to name (FS §10); handing it to the
        // same anonymous caller on the success path would undo that.
        ContentStreaming.SetContentHeaders(http.Response, info, size, isPartial, start, end, length, includePspsHeaders: false);
        http.Response.Headers.ContentDisposition = Attachment(info.Node.Name);

        if (HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = isPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            return Results.Empty;
        }

        var range = isPartial ? new ByteRange(start, end) : (ByteRange?)null;

        // Opened BEFORE the permit is spent. OpenAsync writes no byte of the response, so "counted before
        // the first byte" still holds — but a partition that went disabled, or a provider that errors, now
        // costs a 502/503 and not the share itself: on a max-downloads-of-1 link a spent permit would have
        // destroyed it permanently, and the recipient's retry would read as "already used".
        // Pinned by A_backend_failure_at_open_does_not_spend_the_download.
        var result = await download.OpenAsync(info, range, ct).ConfigureAwait(false);
        await using (result.ConfigureAwait(false))
        {
            if (!await shares.TryConsumeAsync(access.Share, ct).ConfigureAwait(false))
            {
                // The row stopped qualifying between the resolve and now — a concurrent download took the
                // last permit. That is the share being gone, and it reads exactly like every other way it
                // can be. The `await using` closes the stream this never read from.
                throw new NotFoundException(GoneMessage);
            }

            // The id, never the token: this line ends up in a file somebody else can read.
            log.LogInformation(
                "Served share {ShareId}, download {Downloads} of {MaxDownloads}",
                access.Share.Id,
                access.Share.Downloads,
                access.Share.MaxDownloads);

            await ContentStreaming.CopyAsync(http, result, metrics, log, access.Share.Id, ct).ConfigureAwait(false);
        }

        return Results.Empty;
    }

    /// <summary>FS §10: <c>?p=&lt;password&gt;</c> or <c>Authorization: Bearer &lt;password&gt;</c>. The
    /// query parameter wins, because it is the one a shared link can carry.
    ///
    /// <para>A Bearer value that starts <c>psps_</c> is read as "no password supplied", not as a wrong one.
    /// On this route the Bearer channel carries the share password and nothing else, so a ps-ps API key in
    /// that header is an operator's tooling attaching its own credential — counting it as a guess would let
    /// an operator testing their own link lock the share for fifteen minutes in ten requests. A password
    /// that legitimately begins <c>psps_</c> is still accepted through <c>?p=</c>.</para></summary>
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
        if (string.IsNullOrEmpty(value) || value.StartsWith(ApiKeyFormat.TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        return value;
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
