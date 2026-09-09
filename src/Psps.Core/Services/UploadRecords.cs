using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>What <see cref="UploadPreparer.PrepareAsync"/> is asked to place (DS §6.1 steps 3-4).
/// <paramref name="Size"/> null means the length is unknown (FS §5.5: the first candidate is taken and no
/// space is reserved). <paramref name="Preflight"/> runs on a candidate that has passed reservation, adapter
/// and folder creation but before it is accepted — a provider-side pre-flight (opening a resumable session)
/// whose failure is treated exactly like a failed prepare, so it can still trigger fallback. Whatever it
/// returns is handed back in <see cref="Prepared.PreflightResult"/>.</summary>
public sealed record PrepareRequest(
    VirtualPath Path,
    long? Size,
    string? PartitionOverride,
    string OwnerKind,
    string? OwnerId,
    Func<Prepared, CancellationToken, Task<object?>>? Preflight = null);

/// <summary>One candidate's successful prepare (DS §6.1 step 4): where the body will be written, through what
/// adapter, the reservation held for it (null when the size was unknown) and whatever the optional pre-flight
/// produced.</summary>
public sealed record Prepared(
    Partition Partition,
    IStorageAdapter Adapter,
    ProviderPath TempPath,
    Reservation? Reservation,
    object? PreflightResult = null);

/// <summary>The node metadata an upload writes (FS §13): everything about the file that is not its bytes.</summary>
public sealed record NodeMeta(
    string? ContentType,
    DateTimeOffset? Mtime,
    IReadOnlyDictionary<string, string>? UserMeta);

/// <summary>Everything <see cref="UploadCommitter.CommitAsync"/> needs to run DS §6.1 steps 7-10 on content
/// that is already sitting at <paramref name="TempPath"/> on <paramref name="Partition"/>.</summary>
public sealed record CommitInput(
    VirtualPath Path,
    Partition Partition,
    IStorageAdapter Adapter,
    ProviderPath TempPath,
    PutResult TempResult,
    string Sha256,
    string Md5,
    long Size,
    string ETag,
    string? ContentType,
    DateTimeOffset? Mtime,
    IReadOnlyDictionary<string, string>? UserMeta,
    Reservation? Reservation,
    bool FailIfExists)
{
    public NodeMeta Meta => new(ContentType, Mtime, UserMeta);
}

/// <summary>REST <c>POST /v1/uploads</c> (FS §6.2) and S3 <c>CreateMultipartUpload</c> (<paramref name="Kind"/>
/// <c>"s3"</c>). <paramref name="Size"/> null means the total length is not known yet — an S3 multipart upload
/// never declares one. <paramref name="UserMeta"/> is the S3 <c>x-amz-meta-*</c> set; REST passes null.</summary>
public sealed record BeginUploadRequest(
    VirtualPath Path,
    long? Size,
    string? ExpectedSha256,
    string? ContentType,
    DateTimeOffset? Mtime,
    string? PartitionOverride,
    bool Overwrite,
    string ApiKeyId,
    string Kind,
    IReadOnlyDictionary<string, string>? UserMeta = null);

/// <summary>The client-visible state of a resumable upload session (FS §6.2). The fields after
/// <paramref name="Path"/> are what the S3 surface needs: its own opaque upload id, the metadata a
/// <c>CreateMultipartUpload</c> carried, the session <paramref name="Kind"/> that keeps REST and S3 sessions
/// invisible to one another, and <paramref name="CreatedAt"/> for <c>ListMultipartUploads</c>'s
/// <c>Initiated</c>.</summary>
public sealed record UploadStatus(
    string UploadId,
    int NextPart,
    long BytesReceived,
    long PartSize,
    DateTimeOffset ExpiresAt,
    long? DeclaredSize,
    VirtualPath Path,
    string Kind,
    string? ContentType,
    IReadOnlyDictionary<string, string>? UserMeta,
    string? S3UploadId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt);

/// <summary>One recorded part of a session, forwarded or still buffered — what S3's <c>ListParts</c>
/// reports. <paramref name="Md5"/> is lower-case hex, the part ETag.</summary>
public sealed record UploadPartInfo(int PartNumber, long Size, string Md5, bool Buffered);

/// <summary>The result of one <c>PUT /v1/uploads/{id}/parts/{n}</c> (or one S3 <c>UploadPart</c>).
/// <paramref name="Buffered"/> is true when the part was written to the bounded part buffer instead of being
/// forwarded (DS §6.3). <paramref name="Md5"/> is the part's MD5 as lower-case hex — the value recorded in
/// <c>upload_parts.md5</c>, which the S3 surface returns as the part ETag. It is not part of the REST
/// response.</summary>
public sealed record PartOutcome(int PartNumber, bool Buffered, int NextPart, long BytesReceived, string Md5);
