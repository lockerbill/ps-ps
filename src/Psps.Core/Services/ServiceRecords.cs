using System.Text.Json.Nodes;
using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Limit is clamped to 1..5000 by <see cref="NamespaceService"/>.</summary>
public sealed record ListOptions(bool Recursive = false, string? Cursor = null, int Limit = 1000);

/// <summary>What the REST API renders for one node (FS §13). <see cref="Blob"/>/<see cref="Partition"/> are
/// non-null only for file nodes.</summary>
public sealed record NodeInfo(Node Node, Blob? Blob, Partition? Partition);

/// <summary><paramref name="UserMeta"/> is the S3 <c>x-amz-meta-*</c> set stored on the node (FS §14.3);
/// REST leaves it null, which means "write no metadata" rather than "clear what is there".
///
/// <para><paramref name="ExpectedSha256"/> and <paramref name="ExpectedMd5"/> are lower-case hex digests the
/// client declared for the body (S3's <c>x-amz-checksum-sha256</c> and <c>Content-MD5</c>). Both are checked
/// against the bytes that actually arrived BEFORE the commit, so a mismatch leaves whatever was at the path
/// exactly as it was.</para></summary>
public sealed record PutRequest(
    VirtualPath Path,
    Stream Content,
    long Length,
    string? ContentType,
    DateTimeOffset? Mtime,
    string? ExpectedSha256,
    string? PartitionOverride,
    bool FailIfExists,
    IReadOnlyDictionary<string, string>? UserMeta = null,
    string? ExpectedMd5 = null);

/// <summary><see cref="Created"/> is false when the request overwrote an existing live node (HTTP 200 vs 201).</summary>
public sealed record PutOutcome(NodeInfo Node, bool Created);

/// <summary><see cref="DisposeAsync"/> disposes <see cref="Content"/>.</summary>
public sealed record DownloadResult(NodeInfo Node, Stream Content, long Start, long Length, long TotalSize, bool IsPartial) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public sealed record PartitionCreate(string Name, string Provider, string? Root, JsonObject Config, IReadOnlyList<string>? Tags, int? Priority);

/// <summary>The mutable half of a partition (FS §4.1–4.2, <c>PATCH /v1/partitions/{id}</c>). Every field is
/// optional and null means "leave alone" — except <see cref="CapacityOverrideBytes"/>, where "leave alone" and
/// "clear the override" are different requests and so need <see cref="Optional{T}"/>.</summary>
public sealed record PartitionPatch(
    string? Name = null,
    PartitionState? State = null,
    int? Priority = null,
    IReadOnlyList<string>? Tags = null,
    long? HeadroomBytes = null,
    double? HeadroomPercent = null,
    Optional<long?> CapacityOverrideBytes = default);

public sealed record CreatedApiKey(ApiKey Key, string Token);
