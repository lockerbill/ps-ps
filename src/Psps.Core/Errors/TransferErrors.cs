namespace Psps.Core.Errors;

public sealed class ChecksumMismatchException(string message) : PspsException("ChecksumMismatch", message);

/// <summary>Client omitted Content-Length on a body that must be streamed with a known length (maps to HTTP 411).</summary>
public sealed class LengthRequiredException(string message) : PspsException("LengthRequired", message);

public sealed class InsufficientStorageException(string message) : PspsException("InsufficientStorage", message);

/// <summary>A provider read stream ended before the blob's recorded size. The blob is flagged
/// <c>size-mismatch</c> and the response is aborted mid-body (a truncated body must never look complete).</summary>
public sealed class TruncatedContentException(string message) : PspsException("TruncatedContent", message);

public sealed class PartitionUnavailableException(string partitionName, string message)
    : PspsException("PartitionUnavailable", message)
{
    public string PartitionName { get; } = partitionName;
}

public sealed class PartitionReadOnlyException(string message) : PspsException("PartitionReadOnly", message);

public sealed class RuleValidationException(string message) : PspsException("RuleValidation", message);

/// <summary>A resumable-upload part arrived ahead of the one the session expects next and could not be
/// buffered (the <c>upload.partBufferBytes</c> budget is full or zero — DS §6.2/§6.3). The client retries
/// from <see cref="NextPart"/>; maps to HTTP 409 with <c>details.nextPart</c>.</summary>
public sealed class PartOutOfOrderException : PspsException
{
    public PartOutOfOrderException(int nextPart)
        : base("PartOutOfOrder", $"Out-of-order part; part {nextPart} is expected next.")
    {
        NextPart = nextPart;
        Details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["nextPart"] = nextPart };
    }

    public int NextPart { get; }
}

/// <summary>A part number already received was re-sent with different content (DS §6.2: an identical resend
/// is idempotent, a different one is a client bug because the earlier bytes are already forwarded and
/// hashed). Maps to HTTP 400.</summary>
public sealed class InvalidPartException(string message) : PspsException("InvalidPart", message);

/// <summary>The upload session's <c>expires_at</c> has passed (<c>upload.sessionTtl</c> after the last part).
/// Maps to HTTP 410 — the session is gone and cannot be resumed.</summary>
public sealed class UploadExpiredException(string message) : PspsException("UploadExpired", message);

/// <summary>The persisted resumable-upload state and the provider disagree — the process died between
/// forwarding a part and committing the row, the provider dropped or rewrote the temp object, or the
/// completed object is not the size that was forwarded. The session is torn down and the client must start a
/// new upload; maps to HTTP 409.</summary>
public sealed class UploadCorruptedException(string message) : PspsException("UploadCorrupted", message);
