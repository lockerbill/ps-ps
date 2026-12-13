namespace Psps.Core.Hashing;

/// <summary>S3 composite ETag (FS §6.4): for a multipart object it is the MD5 of the concatenated per-part
/// MD5 bytes (not their hex strings), hex-encoded, followed by <c>-&lt;partCount&gt;</c> — including when
/// there is only a single part, matching S3's own convention for a completed multipart upload.</summary>
public static class CompositeETag
{
    public static string Compute(IReadOnlyList<byte[]> partMd5s)
    {
        ArgumentNullException.ThrowIfNull(partMd5s);

        if (partMd5s.Count == 0)
        {
            throw new ArgumentException("At least one part MD5 is required.", nameof(partMd5s));
        }

        var md5 = new IncrementalMd5();
        foreach (var part in partMd5s)
        {
            md5.Append(part);
        }

        var digest = md5.Finish();
        return $"{Convert.ToHexStringLower(digest)}-{partMd5s.Count}";
    }

    public static string Quote(string etag) => "\"" + etag + "\"";
}
