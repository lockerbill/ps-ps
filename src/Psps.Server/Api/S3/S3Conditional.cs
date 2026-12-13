using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace Psps.Server.Api.S3;

/// <summary>The conditional headers on <c>GetObject</c>/<c>HeadObject</c> and their
/// <c>x-amz-copy-source-if-*</c> counterparts on <c>CopyObject</c> and <c>UploadPartCopy</c> (FS §14.2).
///
/// <para>Precedence follows RFC 7232 §6: an entity-tag condition is evaluated and the date condition beside
/// it is ignored, so <c>If-Match</c> beats <c>If-Unmodified-Since</c> and <c>If-None-Match</c> beats
/// <c>If-Modified-Since</c>. A date nobody can parse is ignored rather than refused (§3.3). Dates are
/// compared at second resolution because that is all an HTTP-date carries.</para></summary>
public static class S3Conditional
{
    /// <summary>True when the read should answer <c>304 Not Modified</c>; throws
    /// <c>412 PreconditionFailed</c> when a condition the client asked for does not hold.</summary>
    public static bool NotModified(HttpRequest request, string etag, DateTimeOffset lastModified, string? resource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var headers = request.Headers;

        if (headers.IfMatch.Count > 0)
        {
            if (!Matches(headers.IfMatch, etag))
            {
                throw PreconditionFailed(resource);
            }
        }
        else if (ParseDate(headers.IfUnmodifiedSince) is { } unmodifiedSince && Seconds(lastModified) > Seconds(unmodifiedSince))
        {
            throw PreconditionFailed(resource);
        }

        if (headers.IfNoneMatch.Count > 0)
        {
            return Matches(headers.IfNoneMatch, etag);
        }

        return ParseDate(headers.IfModifiedSince) is { } modifiedSince && Seconds(lastModified) <= Seconds(modifiedSince);
    }

    /// <summary>The four <c>x-amz-copy-source-if-*</c> headers. A copy has no 304 to offer, so every
    /// condition that does not hold — including the two that would make a read a 304 — is a 412, which is
    /// what S3 answers.</summary>
    public static void CheckCopySource(HttpRequest request, string etag, DateTimeOffset lastModified, string? resource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var headers = request.Headers;

        var ifMatch = headers["x-amz-copy-source-if-match"];
        var ifNoneMatch = headers["x-amz-copy-source-if-none-match"];

        if (ifMatch.Count > 0)
        {
            if (!Matches(ifMatch, etag))
            {
                throw PreconditionFailed(resource);
            }
        }
        else if (ParseDate(headers["x-amz-copy-source-if-unmodified-since"]) is { } unmodifiedSince &&
                 Seconds(lastModified) > Seconds(unmodifiedSince))
        {
            throw PreconditionFailed(resource);
        }

        if (ifNoneMatch.Count > 0)
        {
            if (Matches(ifNoneMatch, etag))
            {
                throw PreconditionFailed(resource);
            }

            return;
        }

        if (ParseDate(headers["x-amz-copy-source-if-modified-since"]) is { } modifiedSince &&
            Seconds(lastModified) <= Seconds(modifiedSince))
        {
            throw PreconditionFailed(resource);
        }
    }

    /// <summary>RFC 7232 §2.3: <c>*</c> matches any existing representation, a <c>W/</c> prefix is dropped
    /// before comparison (our ETags are always strong), and a header may carry a comma-separated list.</summary>
    private static bool Matches(StringValues header, string etag)
    {
        foreach (var candidate in header)
        {
            if (candidate is null)
            {
                continue;
            }

            foreach (var raw in candidate.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
                if (token == "*" || string.Equals(token, etag, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static DateTimeOffset? ParseDate(StringValues header) =>
        header.Count > 0 &&
        DateTimeOffset.TryParse(header[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>An HTTP-date has no sub-second part, so a stored mtime must be compared without one or a
    /// file written 300 ms into a second would look newer than the date it was reported with.</summary>
    private static long Seconds(DateTimeOffset value) => value.ToUnixTimeSeconds();

    private static S3Exception PreconditionFailed(string? resource) =>
        new(412, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold", resource);
}
