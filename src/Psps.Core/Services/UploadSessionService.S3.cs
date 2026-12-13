using System.Security.Cryptography;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Services;

/// <summary>The S3-multipart half of <see cref="UploadSessionService"/> (contracts "Multipart on the S3
/// surface"): the opaque upload id the S3 surface hands out, and the part rules that differ from REST's fixed
/// part size. Everything else — ordered forwarding, the bounded part buffer, the hash state, completion —
/// is shared with REST sessions verbatim.</summary>
public sealed partial class UploadSessionService
{
    /// <summary>A resumable REST session (FS §6.2).</summary>
    public const string KindRest = "rest";

    /// <summary>An S3 multipart upload. Such a session is invisible to the REST upload endpoints and vice
    /// versa; only its <see cref="Upload.S3UploadId"/> is ever shown to an S3 client.</summary>
    public const string KindS3 = "s3";

    /// <summary>S3's part-number ceiling.</summary>
    public const int S3MaxPartNumber = 10_000;

    /// <summary>S3's per-part maximum (5 GiB).</summary>
    public const long S3MaxPartSize = 5L * 1024 * 1024 * 1024;

    /// <summary>S3's per-part minimum (5 MiB) — enforced at complete time, not at write time, because a short
    /// part may legitimately be the last one arriving early.</summary>
    public const long S3MinPartSize = 5L * 1024 * 1024;

    /// <summary>The characters a new upload id may start with: base64url minus <c>-</c> and <c>_</c>.</summary>
    private const string S3UploadIdLeads = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>One random letter or digit, then 24 random bytes as base64url: opaque, unguessable and safe in
    /// a URL query string, which is where an S3 client carries <c>uploadId</c>. The lead character is there so
    /// an id never starts with <c>-</c> (the aws CLI reads <c>--upload-id -Ab…</c> as a missing argument) or
    /// <c>_</c>; it adds to the 192 random bits rather than taking from them. Ids are opaque to clients and
    /// only ever looked up whole, so ids handed out before this lead was added stay valid.</summary>
    internal static string NewS3UploadId() =>
        S3UploadIdLeads[RandomNumberGenerator.GetInt32(S3UploadIdLeads.Length)]
        + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    /// <summary>Looks a session up by the id the S3 surface handed out (<c>uploadId</c> on every multipart
    /// request). Throws <see cref="NotFoundException"/> when there is no such session, which the S3 router
    /// maps to <c>NoSuchUpload</c>.</summary>
    public async Task<UploadStatus> GetByS3UploadIdAsync(string s3UploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(s3UploadId);

        var row = await uploads.GetByS3UploadIdAsync(s3UploadId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Multipart upload '{s3UploadId}' was not found.");

        EnsureNotExpired(row);
        return ToStatus(row);
    }

    /// <summary>Every part recorded for a session, ascending — forwarded and still-buffered alike, because
    /// both have been received and both carry the ETag S3's <c>ListParts</c> must report.</summary>
    public async Task<IReadOnlyList<UploadPartInfo>> GetPartsAsync(string uploadId, CancellationToken ct)
    {
        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        EnsureNotExpired(row);

        var parts = await uploads.GetPartsAsync(row.Id, ct).ConfigureAwait(false);
        return [.. parts.OrderBy(p => p.PartNumber)
            .Select(p => new UploadPartInfo(p.PartNumber, p.Size, p.Md5, !IsForwarded(p)))];
    }

    private static bool IsS3(Upload row) => string.Equals(row.Kind, KindS3, StringComparison.Ordinal);

    /// <summary>Part rules for an S3 session. There is no fixed part size: only the part-number range and the
    /// 5 GiB ceiling can be decided from the request alone, so both are checked from
    /// <c>Content-Length</c> without touching the body. The 5 MiB minimum cannot be checked here — a short
    /// part may be the last one, which S3 allows and which may arrive before the parts it follows — so it is
    /// left to <see cref="EnsureS3PartSizes"/> at complete time.</summary>
    private static void ValidateS3PartRequest(int partNumber, long length)
    {
        if (partNumber > S3MaxPartNumber)
        {
            throw new ValidationException($"Part numbers must be between 1 and {S3MaxPartNumber}.");
        }

        if (length > S3MaxPartSize)
        {
            throw new ValidationException(
                $"EntityTooLarge: part {partNumber} is {length} bytes; the maximum part size is {S3MaxPartSize} bytes.");
        }
    }

    /// <summary>S3's "every part but the last must be at least 5 MiB", applied at complete time over the parts
    /// actually forwarded. Throwing here leaves the session open on purpose: the client may abort it, or
    /// re-upload the offending part before completing again.</summary>
    private static void EnsureS3PartSizes(IReadOnlyList<UploadPart> forwardedInOrder)
    {
        var last = forwardedInOrder[^1].PartNumber;

        foreach (var part in forwardedInOrder)
        {
            if (part.PartNumber != last && part.Size < S3MinPartSize)
            {
                throw new ValidationException(
                    $"EntityTooSmall: part {part.PartNumber} is {part.Size} bytes; every part but the last must be at least {S3MinPartSize} bytes.");
            }
        }
    }
}
