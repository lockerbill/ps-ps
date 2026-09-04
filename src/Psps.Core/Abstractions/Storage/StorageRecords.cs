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
