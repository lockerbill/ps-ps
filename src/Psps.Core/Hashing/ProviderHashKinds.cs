using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Hashing;

/// <summary>The <c>blobs.provider_hash_kind</c> values (DS §3.2, ADR-0016). The kind is what makes a stored
/// provider hash comparable: two providers' checksums of the same bytes are different strings, so a scrub
/// compares only when the kinds match.</summary>
public static class ProviderHashKinds
{
    public const string Md5 = "md5";
    public const string Sha256 = "sha256";
    public const string QuickXor = "quickxor";
    public const string Dropbox = "dropbox";

    /// <summary>S3's ETag for a multipart object: the MD5 of the per-part MD5s plus <c>-&lt;partCount&gt;</c>.
    /// It is recorded at upload, where the part boundaries are known, and can never be recomputed from the
    /// finished object's bytes — see <see cref="ProviderHasher"/>.</summary>
    public const string CompositeETag = "composite-etag";

    /// <summary>Which hash a partition's provider speaks, or null for one that exposes none (LocalFs). Real
    /// adapters advertise exactly one; the order here is the capability flags' own, so the answer is
    /// deterministic for a hypothetical adapter advertising two.</summary>
    public static string? ForCapabilities(AdapterCapabilities caps)
    {
        if (caps.HasFlag(AdapterCapabilities.ProviderMd5))
        {
            return Md5;
        }

        if (caps.HasFlag(AdapterCapabilities.ProviderSha256))
        {
            return Sha256;
        }

        if (caps.HasFlag(AdapterCapabilities.ProviderQuickXor))
        {
            return QuickXor;
        }

        return caps.HasFlag(AdapterCapabilities.ProviderDropboxHash) ? Dropbox : null;
    }
}
