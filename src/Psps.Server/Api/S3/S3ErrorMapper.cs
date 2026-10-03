using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Index;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Api.S3;

/// <summary>Turns any exception a handler can raise into the S3 answer for it (FS §14.3, §15). This is the
/// S3 surface's own equivalent of <c>PspsExceptionHandler</c>: the two must agree on nothing except that
/// neither leaks a provider message or a secret to the client.
///
/// <para>The mapping is by exception type, refined by <paramref name="resource"/> where S3 draws a
/// distinction the Core does not — a missing volume is <c>NoSuchBucket</c> and a missing file is
/// <c>NoSuchKey</c>, but both are a <see cref="NotFoundException"/>. A handler that knows better than the
/// table (a <see cref="ConflictException"/> that is not a non-empty bucket, a
/// <see cref="PartOutOfOrderException"/> raised by <c>CompleteMultipartUpload</c> rather than
/// <c>UploadPart</c>) should catch and throw the <see cref="S3Exception"/> it wants; those pass through
/// here untouched.</para></summary>
public static class S3ErrorMapper
{
    private const string InternalMessage = "We encountered an internal error. Please try again.";
    private const string IndexBusyMessage = "The index is busy. Please reduce your request rate.";

    public static S3Exception Map(Exception ex, string? resource)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            S3Exception already => already.WithResource(resource),

            NotFoundException e => new S3Exception(
                404, IsBucketResource(resource) ? "NoSuchBucket" : "NoSuchKey", e.Message, resource),
            BlobNotFoundException e => new S3Exception(404, "NoSuchKey", e.Message, resource),
            StorageNotFoundException => new S3Exception(
                404, IsBucketResource(resource) ? "NoSuchBucket" : "NoSuchKey", "The specified key does not exist.", resource),

            InvalidPathException e => new S3Exception(400, PathCode(e, resource), e.Message, resource),

            AlreadyExistsException e => new S3Exception(409, "BucketAlreadyExists", e.Message, resource),

            // A folder job holds a lock at, under or above this path (FS §3.3). OperationAborted is S3's own
            // "a conflicting conditional operation is in progress; try again" — which is exactly the shape of
            // this, and is retryable in a way BucketNotEmpty is not. The message names the job.
            JobConflictException e => new S3Exception(409, "OperationAborted", e.Message, resource),

            ConflictException e => new S3Exception(409, "BucketNotEmpty", e.Message, resource),
            PreconditionFailedException e => new S3Exception(412, "PreconditionFailed", e.Message, resource),
            ChecksumMismatchException e => new S3Exception(400, "BadDigest", e.Message, resource),
            LengthRequiredException e => new S3Exception(411, "MissingContentLength", e.Message, resource),

            // The UploadPart reading: the part cannot be buffered right now, so the client should back off
            // and resend it. CompleteMultipartUpload's handler maps the same exception to InvalidPart.
            PartOutOfOrderException e => new S3Exception(503, "SlowDown", e.Message, resource),
            InvalidPartException e => new S3Exception(400, "InvalidPart", e.Message, resource),

            // Both mean "this upload id is not usable any more, start a new one", which is what NoSuchUpload
            // tells an S3 client; S3 has no separate code for a session we tore down ourselves.
            UploadExpiredException e => new S3Exception(404, "NoSuchUpload", e.Message, resource),
            UploadCorruptedException e => new S3Exception(404, "NoSuchUpload", e.Message, resource),

            RangeNotSatisfiableException e => new S3Exception(416, "InvalidRange", e.Message, resource),

            // FS §14.3: S3 has no 507, so a placement failure is a ServiceUnavailable whose message names
            // the real condition.
            InsufficientStorageException e => new S3Exception(
                503, "ServiceUnavailable", $"InsufficientStorage: {e.Message}", resource),
            PartitionUnavailableException e => new S3Exception(503, "ServiceUnavailable", e.Message, resource),
            PartitionReadOnlyException e => new S3Exception(403, "AccessDenied", e.Message, resource),

            UnauthorizedException e => new S3Exception(403, "AccessDenied", e.Message, resource),
            ForbiddenException e => new S3Exception(403, "AccessDenied", e.Message, resource),

            ValidationException e => new S3Exception(400, "InvalidArgument", e.Message, resource),

            // A chunked body that does not obey the protocol. A chunk signature that does not verify is an
            // authentication failure and reads as one to the client.
            S3ProtocolException e when e.Code == "InvalidChunkSignature" =>
                new S3Exception(403, "SignatureDoesNotMatch", e.Message, resource),
            S3ProtocolException e => new S3Exception(400, e.Code, e.Message, resource),

            // FS §15 / ADR-0025: a provider refusing a name (a case-only collision on a case-insensitive
            // provider, most often). S3 has no plain "Conflict" code; OperationAborted is its 409 for "a
            // conflicting operation" and does not claim a bucket is involved the way BucketNotEmpty or
            // BucketAlreadyExists would. The adapters keep paths and tokens out of these messages.
            StorageConflictException e => new S3Exception(409, "OperationAborted", e.Message, resource),

            StorageRateLimitedException e => new S3Exception(503, "SlowDown", e.Message, resource),
            StorageUnavailableException e => new S3Exception(503, "ServiceUnavailable", e.Message, resource),

            // Deliberately not e.Message: a provider's own text can carry an absolute path, a bucket key or
            // another internal detail. The full message goes to the log against this request id, exactly as
            // PspsExceptionHandler does for the REST surface.
            StorageException => new S3Exception(502, "InternalError", "provider error", resource),

            // Any other domain exception still answers with its own shape rather than an opaque 500.
            PspsException e => new S3Exception(400, "InvalidArgument", e.Message, resource),

            BadHttpRequestException e when e.StatusCode == StatusCodes.Status413PayloadTooLarge =>
                new S3Exception(400, "EntityTooLarge", e.Message, resource),
            BadHttpRequestException e => new S3Exception(400, "InvalidRequest", e.Message, resource),

            // DS §4 / ADR-0035: an index write that waited out the busy timeout and still found the write lock
            // taken. The same request goes through once the lock is free, so SlowDown — which every S3 client
            // retries with backoff — rather than a 500.
            _ when SqliteBusy.Is(ex) => new S3Exception(503, "SlowDown", IndexBusyMessage, resource),

            _ => new S3Exception(500, "InternalError", InternalMessage, resource),
        };
    }

    /// <summary>True when the resource names a bucket and nothing below it (<c>/photos</c>), which is what
    /// separates <c>NoSuchBucket</c> from <c>NoSuchKey</c> and <c>InvalidBucketName</c> from
    /// <c>InvalidArgument</c>.</summary>
    private static bool IsBucketResource(string? resource)
    {
        if (string.IsNullOrEmpty(resource))
        {
            return false;
        }

        var trimmed = resource.TrimStart('/').TrimEnd('/');
        return trimmed.Length > 0 && !trimmed.Contains('/', StringComparison.Ordinal);
    }

    private static string PathCode(InvalidPathException e, string? resource) => e.Reason switch
    {
        // A path over 1024 bytes is a key that is too long; the bucket name is capped at 63 long before this.
        "TooLong" => "KeyTooLongError",
        "InvalidVolumeName" => "InvalidBucketName",
        _ => IsBucketResource(resource) ? "InvalidBucketName" : "InvalidArgument",
    };
}
