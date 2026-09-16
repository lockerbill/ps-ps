using Psps.Core.Domain;
using Psps.Core.Services;

namespace Psps.Server.Api.Rest;

public sealed record PartitionRefJson(string Id, string Name);

/// <summary>Node JSON exactly per FS §13.</summary>
public sealed record NodeJson(
    string Path,
    string Name,
    string Kind,
    long Size,
    string? Sha256,
    string? Md5,
    string? Etag,
    string? ContentType,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    PartitionRefJson? Partition,
    string? BlobId,
    bool Canonical,
    int RefCount,
    string Integrity,
    string State)
{
    /// <summary>Folders never have blob-derived fields (FS §13): size 0, hashes/etag/contentType/partition/
    /// blobId null, canonical false, refCount 0, integrity "ok".</summary>
    public static NodeJson From(NodeInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var node = info.Node;
        var isFile = node.Kind == NodeKind.File;
        var blob = isFile ? info.Blob : null;
        var partition = isFile ? info.Partition : null;

        return new NodeJson(
            Path: node.Path,
            Name: node.Name,
            Kind: isFile ? "file" : "folder",
            Size: isFile ? node.Size : 0,
            Sha256: blob?.Sha256,
            Md5: blob?.Md5,
            Etag: blob?.ETag,
            ContentType: isFile ? node.ContentType : null,
            CreatedAt: node.CreatedAt,
            ModifiedAt: node.Mtime,
            Partition: partition is null ? null : new PartitionRefJson(partition.Id, partition.Name),
            BlobId: isFile ? node.BlobId : null,
            Canonical: isFile && node.IsCanonical,
            RefCount: blob?.RefCount ?? 0,
            Integrity: isFile ? ToIntegrityText(blob?.VerifyStatus) : "ok",
            State: ToStateText(node.State));
    }

    /// <summary>FS §8.2's <c>verifyStatus</c> wire values. Shared with the integrity endpoints, so a node's
    /// <c>integrity</c> field and a row of <c>GET /v1/integrity/issues</c> can never drift apart.</summary>
    internal static string ToIntegrityText(VerifyStatus? status) => status switch
    {
        VerifyStatus.Ok => "ok",
        VerifyStatus.Missing => "missing",
        VerifyStatus.SizeMismatch => "size-mismatch",
        VerifyStatus.HashMismatch => "hash-mismatch",
        _ => "unverifiable",
    };

    private static string ToStateText(NodeState state) => state switch
    {
        NodeState.Live => "live",
        NodeState.Trashed => "trashed",
        NodeState.Missing => "missing",
        _ => state.ToString().ToLowerInvariant(),
    };
}
