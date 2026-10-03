using System.Globalization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Server.Api.S3;

/// <summary>The <c>x-amz-copy-source</c> family of headers, shared by <c>CopyObject</c> and
/// <c>UploadPartCopy</c> (FS §14.2) so the two operations can never disagree about which object a request
/// names. The <c>x-amz-copy-source-if-*</c> conditions are <see cref="S3Conditional.CheckCopySource"/>.</summary>
public static class S3CopySource
{
    public const string Header = "x-amz-copy-source";

    public const string RangeHeader = "x-amz-copy-source-range";

    private const string RangeFormMessage =
        "The x-amz-copy-source-range value must be of the form bytes=first-last where first and last are " +
        "the zero-based offsets of the first and last bytes to copy";

    /// <summary>The source path, written <c>/bucket/key</c> or <c>bucket/key</c> and percent-decoded. A
    /// <c>?versionId=</c> may only name <c>null</c>: there is no versioning (FS §14.3), so any other id asks
    /// for content psps does not hold, and copying the current bytes instead would silently copy the wrong
    /// thing. The flag says whether the source key was written in the folder-marker spelling, which the
    /// path itself cannot record: <see cref="VirtualPath.TryParse"/> drops the trailing empty
    /// segment.</summary>
    public static (VirtualPath Path, bool IsMarkerKey) Path(HttpRequest request, string resource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var raw = request.Headers[Header].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new S3Exception(400, "InvalidArgument", "x-amz-copy-source is required.", resource);
        }

        // Split before decoding: a '?' that is part of the key arrives encoded as %3F.
        var mark = raw.IndexOf('?', StringComparison.Ordinal);
        if (mark >= 0)
        {
            RejectVersion(raw[(mark + 1)..], resource);
            raw = raw[..mark];
        }

        var decoded = Uri.UnescapeDataString(raw);
        if (!decoded.StartsWith('/'))
        {
            decoded = "/" + decoded;
        }

        if (!VirtualPath.TryParse(decoded, out var path, out _) || path.Depth < 2)
        {
            throw new S3Exception(
                400, "InvalidArgument", "The x-amz-copy-source you specified is not valid.", resource);
        }

        return (path, decoded.EndsWith('/'));
    }

    /// <summary><c>x-amz-copy-source-range: bytes=first-last</c>, both ends inclusive, for a source of
    /// <paramref name="size"/> bytes; null (the whole object) when the header is absent. Only that one form
    /// exists for a copy — an open end, a suffix, several ranges or <c>last &lt; first</c> is
    /// <c>InvalidArgument</c>, never read as "the rest of the object". A well-formed range that reaches past
    /// the source is <c>InvalidArgument</c> too — AWS and MinIO answer it that way, not with a <c>GET</c>'s
    /// <c>416 InvalidRange</c> (ruling R15) — and it is never clamped, because a part silently shorter than
    /// the client asked for would be assembled into the wrong object.</summary>
    public static ByteRange? Range(HttpRequest request, long size, string resource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var raw = request.Headers[RangeHeader].ToString();
        if (raw.Length == 0)
        {
            return null;
        }

        const string prefix = "bytes=";
        var dash = raw.IndexOf('-', StringComparison.Ordinal);
        if (!raw.StartsWith(prefix, StringComparison.Ordinal) ||
            dash < 0 ||
            !long.TryParse(raw.AsSpan(prefix.Length, dash - prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var first) ||
            !long.TryParse(raw.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var last) ||
            last < first)
        {
            throw new S3Exception(400, "InvalidArgument", RangeFormMessage, resource);
        }

        if (last >= size)
        {
            throw new S3Exception(
                400,
                "InvalidArgument",
                "Range specified is not valid for source object of size: " + size.ToString(CultureInfo.InvariantCulture),
                resource);
        }

        return new ByteRange(first, last);
    }

    /// <summary>The 404 for a copy source that is not there (ADR-0034): <c>NoSuchBucket</c> naming the
    /// source bucket when the bucket itself is missing, as AWS answers it, and <c>NoSuchKey</c> naming the
    /// source key otherwise. Only reached on the failure path, so the extra index read costs a request that
    /// was going to fail anyway.</summary>
    public static async Task<S3Exception> MissingAsync(NamespaceService names, VirtualPath source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);

        var bucket = "/" + source.Volume;
        bool bucketExists;
        try
        {
            var stat = await names.StatAsync(VirtualPath.Parse(bucket), ct).ConfigureAwait(false);
            bucketExists = stat.Node.Kind == NodeKind.Folder;
        }
        catch (NotFoundException)
        {
            bucketExists = false;
        }

        return bucketExists
            ? new S3Exception(404, "NoSuchKey", "The specified key does not exist.", "/" + source.Value.TrimStart('/'))
            : new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", bucket);
    }

    private static void RejectVersion(string query, string resource)
    {
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            var name = eq < 0 ? pair : pair[..eq];
            if (!string.Equals(name, "versionId", StringComparison.Ordinal))
            {
                continue;
            }

            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (!string.Equals(value, "null", StringComparison.Ordinal))
            {
                throw new S3Exception(400, "InvalidArgument", "Invalid version id specified", resource);
            }
        }
    }
}
