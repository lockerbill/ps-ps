namespace Psps.Core.Domain;

/// <summary>DS §3.2 "uploads" entity. Plain class used directly as an EF entity by Psps.Index. A resumable
/// upload session (REST or S3 multipart): state is re-hydrated from this row on every request (no in-memory
/// session affinity, DS §6.2) — callers serialise per-upload access via <c>UploadLocks</c> (Task 4).</summary>
public sealed class Upload
{
    public required string Id { get; set; }

    /// <summary>"rest" | "s3".</summary>
    public required string Kind { get; set; }

    /// <summary>The virtual path value (DS §3.1 <c>VirtualPath.Value</c>).</summary>
    public required string Path { get; set; }

    public required string PartitionId { get; set; }

    public long? DeclaredSize { get; set; }

    public string? ExpectedSha256 { get; set; }

    public string? ContentType { get; set; }

    public DateTimeOffset? Mtime { get; set; }

    /// <summary>S3 x-amz-meta-* user metadata, as JSON.</summary>
    public string? UserMetaJson { get; set; }

    public long PartSize { get; set; }

    /// <summary>Starts at 1.</summary>
    public int NextPart { get; set; } = 1;

    public long BytesReceived { get; set; }

    /// <summary>Serialised incremental SHA-256 + MD5 state after the last forwarded part (DS §3.2, ≤ 256 bytes).</summary>
    public required byte[] HashState { get; set; }

    /// <summary>Adapter-serialised resumable state (<c>IUploadSession.Serialize()</c>).</summary>
    public required string ProviderSessionJson { get; set; }

    public bool Overwrite { get; set; }

    public required string ApiKeyId { get; set; }

    /// <summary>Nullable, client-visible id for S3 multipart uploads.</summary>
    public string? S3UploadId { get; set; }

    /// <summary>Provider path of the temporary object (DS §3.2 lists it implicitly via
    /// <see cref="ProviderSessionJson"/>; stored explicitly here for direct cleanup/abort access — see
    /// contracts.md ledger ruling, documented in DS §3.2).</summary>
    public required string TempPath { get; set; }

    /// <summary>The reservation (<c>owner_kind = "upload"</c>) backing this session's declared size, when the
    /// size was known at begin time (contracts.md ledger ruling, documented in DS §3.2).</summary>
    public string? ReservationId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
