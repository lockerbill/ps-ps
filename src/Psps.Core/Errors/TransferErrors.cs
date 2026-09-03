namespace Psps.Core.Errors;

public sealed class ChecksumMismatchException(string message) : PspsException("ChecksumMismatch", message);

/// <summary>Client omitted Content-Length on a body that must be streamed with a known length (maps to HTTP 411).</summary>
public sealed class LengthRequiredException(string message) : PspsException("LengthRequired", message);

public sealed class InsufficientStorageException(string message) : PspsException("InsufficientStorage", message);

public sealed class PartitionUnavailableException(string partitionName, string message)
    : PspsException("PartitionUnavailable", message)
{
    public string PartitionName { get; } = partitionName;
}

public sealed class PartitionReadOnlyException(string message) : PspsException("PartitionReadOnly", message);

public sealed class RuleValidationException(string message) : PspsException("RuleValidation", message);
