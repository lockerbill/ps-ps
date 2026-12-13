namespace Psps.Core.Domain;

/// <summary>DS §3.2 "nodes" entity. Plain class used directly as an EF entity by Psps.Index.</summary>
public sealed class Node
{
    public required string Id { get; set; }

    /// <summary>Nullable for volumes.</summary>
    public string? ParentId { get; set; }

    public required string Name { get; set; }

    public NodeKind Kind { get; set; }

    /// <summary>Materialised absolute path; unique among state = live.</summary>
    public required string Path { get; set; }

    public NodeState State { get; set; }

    public long Size { get; set; }

    public string? ContentType { get; set; }

    public DateTimeOffset Mtime { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string? BlobId { get; set; }

    public bool IsCanonical { get; set; }

    /// <summary>S3 x-amz-meta-* user metadata, as JSON.</summary>
    public string? UserMetaJson { get; set; }

    public DateTimeOffset? TrashedAt { get; set; }

    public string? TrashOriginalPath { get; set; }

    public string? TrashReason { get; set; }

    public string? TrashProviderRef { get; set; }
}
