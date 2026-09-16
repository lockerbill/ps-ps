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

/// <summary>What a delete did (FS §3.3): <see cref="Job"/> is non-null when the subtree held at least one
/// file and the work became a <c>folder-delete</c> job, which the REST layer answers with <c>202</c>. A file
/// delete, and a folder delete over a subtree with no files at all, are still synchronous and report
/// <c>null</c>.</summary>
public sealed record DeleteOutcome(Job? Job);

/// <summary>What a move or a copy did (FS §3.3). Exactly one side is non-null: <see cref="Node"/> for the
/// synchronous cases (a file, or a folder whose subtree holds no files), <see cref="Job"/> for the
/// <c>folder-move</c>/<c>folder-copy</c> job the REST layer answers with <c>202</c>.</summary>
public sealed record MoveOutcome(NodeInfo? Node, Job? Job);

/// <summary><see cref="DisposeAsync"/> disposes <see cref="Content"/>.</summary>
public sealed record DownloadResult(NodeInfo Node, Stream Content, long Start, long Length, long TotalSize, bool IsPartial) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public sealed record PartitionCreate(string Name, string Provider, string? Root, JsonObject Config, IReadOnlyList<string>? Tags, int? Priority);

/// <summary>The mutable half of a partition (FS §4.1–4.2, <c>PATCH /v1/partitions/{id}</c>). Every field is
/// optional and null means "leave alone" — except <see cref="CapacityOverrideBytes"/>, where "leave alone" and
/// "clear the override" are different requests and so need <see cref="Optional{T}"/>.</summary>
/// <summary>What a partition PATCH did: the partition as stored, plus the <c>drain</c> job the patch enqueued
/// — non-null only for a patch that moved the partition into <see cref="PartitionState.Draining"/> (FS §4.2).
/// The job is returned rather than looked up afterwards because the two are written in one transaction, and
/// the caller (the REST layer's <c>X-Psps-Job</c> header) must name THAT job, not whichever drain happens to
/// be active by the time it asks.</summary>
public sealed record PartitionUpdate(Partition Partition, Job? DrainJob);

public sealed record PartitionPatch(
    string? Name = null,
    PartitionState? State = null,
    int? Priority = null,
    IReadOnlyList<string>? Tags = null,
    long? HeadroomBytes = null,
    double? HeadroomPercent = null,
    Optional<long?> CapacityOverrideBytes = default);

public sealed record CreatedApiKey(ApiKey Key, string Token);
