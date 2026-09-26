using System.Buffers;
using System.Globalization;
using Psps.Core.Abstractions;
using Psps.Core.Errors;
using Psps.Core.Services;

namespace Psps.Server.Api.Rest;

/// <summary>The download half of <c>GET /v1/files/content</c> (FS §6.3, DS §10.3), factored out of
/// <see cref="FilesEndpoints"/> so the public <c>GET /s/{token}</c> route streams through exactly the same
/// code: conditional handling, range resolution, the response headers and the copy-with-abort.
///
/// <para>Nothing here decides WHAT may be read — that is the caller's (an API key's scope, or a share's
/// token, password and download count). These helpers only turn a resolved <see cref="NodeInfo"/> plus the
/// request's conditional/range headers into the right response.</para></summary>
internal static class ContentStreaming
{
    private const int CopyBufferSize = 81920;

    /// <summary>RFC 7232 §3.2/§3.3: <c>If-None-Match</c> wins outright when present (an <c>If-Modified-Since</c>
    /// beside it is ignored), and only then is the date considered.</summary>
    public static bool IsNotModified(HttpRequest request, string etag, DateTimeOffset lastModified)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifNoneMatch = request.Headers.IfNoneMatch;
        if (ifNoneMatch.Count > 0)
        {
            foreach (var candidate in ifNoneMatch)
            {
                if (candidate is null)
                {
                    continue;
                }

                foreach (var rawToken in candidate.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    // RFC 7232 §2.3: a weak validator is prefixed "W/"; If-None-Match comparison against our
                    // (always strong) ETag is defined to ignore that prefix rather than treat it as a mismatch.
                    var token = rawToken.StartsWith("W/", StringComparison.Ordinal) ? rawToken[2..] : rawToken;
                    if (token == "*" || string.Equals(token, etag, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        var ifModifiedSince = request.Headers.IfModifiedSince;
        if (ifModifiedSince.Count > 0 &&
            DateTimeOffset.TryParse(ifModifiedSince[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var since))
        {
            return TruncateToSeconds(lastModified) <= TruncateToSeconds(since);
        }

        return false;
    }

    /// <summary>The 304/416 short-circuit shared by <c>GET /v1/files/content</c> and <c>GET /s/{token}</c>:
    /// conditional first (RFC 7232), then range (RFC 7233) — the only two pieces of the download flow the
    /// rest of this type did not already unify, so the authenticated and public routes could drift apart
    /// exactly there.
    ///
    /// <para>Returns the terminal <see cref="IResult"/> when the request is answered here (304 or 416, with
    /// their headers already set); <see langword="null"/> means keep going, with
    /// <paramref name="start"/>/<paramref name="end"/>/<paramref name="isPartial"/> holding the byte window to
    /// serve.</para></summary>
    public static IResult? TryShortCircuit(
        HttpResponse response,
        HttpRequest request,
        string etag,
        DateTimeOffset lastModified,
        long size,
        out long start,
        out long end,
        out bool isPartial)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(request);

        if (IsNotModified(request, etag, lastModified))
        {
            response.Headers.ETag = etag;
            response.Headers.LastModified = FormatHttpDate(lastModified);
            start = 0;
            end = size - 1;
            isPartial = false;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (!TryResolveRange(request, size, out start, out end, out isPartial))
        {
            response.Headers.ContentRange = $"bytes */{size}";
            return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        return null;
    }

    /// <summary>Turns the request's <c>Range</c> header into the byte window to serve. A missing or malformed
    /// header is ignored per RFC 7233's leniency: <see langword="true"/> with <paramref name="isPartial"/>
    /// false, i.e. the whole entity. <see langword="false"/> is the one case the caller must answer itself —
    /// a well-formed range this resource cannot satisfy, which is a <c>416</c> carrying
    /// <c>Content-Range: bytes */&lt;size&gt;</c>.</summary>
    public static bool TryResolveRange(HttpRequest request, long size, out long start, out long end, out bool isPartial)
    {
        ArgumentNullException.ThrowIfNull(request);

        start = 0L;
        end = size - 1;
        isPartial = false;

        if (!RangeHeader.TryParse(request.Headers.Range, out var rangeStart, out var rangeEnd, out var suffixLength))
        {
            return true;
        }

        if (suffixLength is { } n)
        {
            var effective = Math.Min(n, size);
            start = size - effective;
            end = size - 1;
        }
        else
        {
            start = rangeStart!.Value;
            end = rangeEnd ?? size - 1;
        }

        if (start < 0 || start >= size || end < start)
        {
            return false;
        }

        if (end > size - 1)
        {
            end = size - 1;
        }

        isPartial = true;
        return true;
    }

    /// <summary>The FS §6.3 response headers. <c>Content-Length</c> is set here, before the first write
    /// (DS §10.3), so a body is never sent without the length the client is entitled to.
    ///
    /// <para><paramref name="includePspsHeaders"/> is false for the public <c>GET /s/{token}</c> route: the
    /// <c>X-Psps-*</c> headers are operator metadata (which partition holds the file, its SHA-256) and an
    /// anonymous recipient has no use for either. The partition name in particular is the one thing the
    /// share route's <c>503</c> goes out of its way not to say (FS §10), so the success path must not hand
    /// it over instead. The rule is flat — the share route emits no <c>X-Psps-*</c> header at all.</para></summary>
    public static void SetContentHeaders(
        HttpResponse response,
        NodeInfo info,
        long size,
        bool isPartial,
        long start,
        long end,
        long length,
        bool includePspsHeaders = true)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(info);

        var blob = info.Blob!;
        response.ContentType = info.Node.ContentType ?? "application/octet-stream";
        response.ContentLength = length;
        response.Headers.ETag = blob.ETag;
        response.Headers.LastModified = FormatHttpDate(info.Node.Mtime);
        response.Headers.AcceptRanges = "bytes";

        if (includePspsHeaders)
        {
            response.Headers["X-Psps-Sha256"] = blob.Sha256;

            if (info.Partition is not null)
            {
                response.Headers["X-Psps-Partition"] = info.Partition.Name;
            }
        }

        if (isPartial)
        {
            response.Headers.ContentRange = $"bytes {start}-{end}/{size}";
        }
    }

    /// <summary>Streams the body. <paramref name="logName"/> names the thing being downloaded in the one log
    /// line this can write — a virtual path for <c>/v1/files/content</c>, a share id for <c>/s/{token}</c>,
    /// where the path is not the anonymous caller's to have. The bytes written are counted out of the blob's
    /// partition (<see cref="CopyCountingAsync"/>).</summary>
    public static async Task CopyAsync(
        HttpContext http,
        DownloadResult result,
        IPspsMetrics metrics,
        ILogger log,
        string logName,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(log);

        http.Response.StatusCode = result.IsPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;

        try
        {
            // The stream DownloadService hands back is already held to `length` and throws when the
            // provider ends early (having flagged the blob size-mismatch), so this is a plain copy.
            await CopyCountingAsync(result.Content, http.Response.Body, metrics, result.Node.Partition?.Name, ct)
                .ConfigureAwait(false);
        }
        catch (TruncatedContentException ex)
        {
            // Headers (including Content-Length) are already on the wire, so the only honest signal
            // left is to kill the connection: a short body must never look like a complete one.
            log.LogError(ex, "Adapter stream for {Subject} ended early; aborting the response", logName);
            http.Abort();
        }
    }

    /// <summary>The download copy both surfaces serve bodies through (this type and S3 <c>GetObject</c>):
    /// <c>CopyToAsync</c>'s loop, except that every chunk the response ACCEPTED is counted as
    /// <c>psps_transfer_bytes_total{direction="out",partition}</c> as soon as its write returns (DS §13). A
    /// client that goes away, or a provider stream that ends early, leaves the count at exactly what was
    /// written — never the whole promised length, and never the chunk whose write failed. A
    /// <paramref name="partition"/> of null (no partition row behind the blob) counts nothing.</summary>
    internal static async Task CopyCountingAsync(
        Stream source,
        Stream destination,
        IPspsMetrics metrics,
        string? partition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(metrics);

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (partition is not null)
                {
                    metrics.TransferBytes(PspsMetricValues.Out, partition, read);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string FormatHttpDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);
}
