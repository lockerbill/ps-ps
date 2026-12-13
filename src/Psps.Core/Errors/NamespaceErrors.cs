namespace Psps.Core.Errors;

public sealed class InvalidPathException(string reason, string message) : PspsException("InvalidPath", message)
{
    /// <summary>Machine-readable reason, e.g. "Empty", "Dot", "Slash", "Control", "Whitespace", "TooLong", "Reserved".</summary>
    public string Reason { get; } = reason;
}

public sealed class NotFoundException(string message) : PspsException("NotFound", message);

public sealed class BlobNotFoundException(string message) : PspsException("BlobNotFound", message);

public sealed class AlreadyExistsException(string message) : PspsException("AlreadyExists", message);

public sealed class ConflictException(string message) : PspsException("Conflict", message);

public sealed class PreconditionFailedException(string message) : PspsException("PreconditionFailed", message);

public sealed class JobConflictException(string message) : PspsException("JobConflict", message);

public sealed class ValidationException(string message) : PspsException("Validation", message);

/// <summary>A Range request could not be satisfied against the resource's current size (HTTP 416).</summary>
public sealed class RangeNotSatisfiableException(string message) : PspsException("RangeNotSatisfiable", message);
