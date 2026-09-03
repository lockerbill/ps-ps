namespace Psps.Core.Domain;

/// <summary>DS §3.2 "blobs" entity. Plain class used directly as an EF entity by Psps.Index.</summary>
public sealed class Blob
{
    public required string Id { get; set; }

    public required string Sha256 { get; set; }

    public required string Md5 { get; set; }

    public long Size { get; set; }

    public required string ETag { get; set; }

    /// <summary>md5|sha256|quickxor|dropbox|composite-etag, or null.</summary>
    public string? ProviderHashKind { get; set; }

    public string? ProviderHash { get; set; }

    public required string PartitionId { get; set; }

    /// <summary>Adapter-specific JSON: Drive file id, S3 key, path, etc.</summary>
    public required string ProviderRef { get; set; }

    /// <summary>The node, live or trashed, whose location the physical object currently occupies.</summary>
    public required string HolderNodeId { get; set; }

    public int RefCount { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastVerifiedAt { get; set; }

    public VerifyStatus VerifyStatus { get; set; } = VerifyStatus.Ok;

    public string? VerifyDetail { get; set; }
}
