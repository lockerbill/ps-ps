using Psps.Core.Paths;

namespace Psps.Core.Abstractions.Storage;

public sealed record ObjectInfo(
    ProviderPath Path,
    ProviderRef Ref,
    bool IsFolder,
    long Size,
    DateTimeOffset? Modified,
    string? Md5,
    string? Sha256,
    string? ProviderHash,
    string? ETag,
    string? ProviderHashKind = null);

/// <summary><paramref name="ProviderHashKind"/> names which algorithm <paramref name="ProviderHash"/> is
/// (<c>md5|sha256|quickxor|dropbox|composite-etag</c>), or null when the provider returned no hash. Core
/// copies it verbatim to <c>blobs.provider_hash_kind</c>; it must never be inferred from which of the other
/// fields happen to be populated, because scrub compares the stored hash using this kind (ADR-0016).</summary>
public sealed record PutResult(
    ProviderRef Ref,
    long Size,
    string? Md5,
    string? Sha256,
    string? ProviderHash,
    string? ETag,
    string? ProviderHashKind = null);

/// <summary>Result of <c>MoveAsync</c>/<c>CopyAsync</c>. <paramref name="ProviderHash"/> and
/// <paramref name="ProviderHashKind"/> are non-null only when the transfer changed the object's provider
/// hash (S3's <c>CopyObject</c> collapses a multipart object into a single-part one whose ETag is a plain
/// MD5; <c>UploadPartCopy</c> yields a new composite). Null means "unchanged — keep what you had", which is
/// what every adapter whose move preserves the object's identity returns. Set both or neither
/// (ADR-0016).</summary>
public sealed record TransferResult(ProviderRef Ref, string? ProviderHash = null, string? ProviderHashKind = null);

public sealed record PartResult(int PartNumber, long Size, string? ETag);

/// <summary>Null fields mean "unknown".</summary>
public sealed record QuotaInfo(long? CapacityBytes, long? UsedBytes);

public sealed record HealthResult(bool Ok, string? Error, QuotaInfo? Quota);

/// <summary>Opaque to Core; adapter-specific JSON identifying an object at the provider.</summary>
public sealed record ProviderRef(string Json);

/// <summary>Inclusive End; End null means "to end of object".</summary>
public readonly record struct ByteRange(long Start, long? End);

public sealed record PutOptions(
    string? ContentType = null,
    DateTimeOffset? Mtime = null,
    IReadOnlyDictionary<string, string>? UserMeta = null,
    string? ExpectedSha256 = null);

public sealed record CompleteOptions(IReadOnlyList<PartResult>? Parts = null);
