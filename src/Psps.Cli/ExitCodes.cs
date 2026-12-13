using Psps.Client;

namespace Psps.Cli;

/// <summary>A client-side usage error (bad arguments, unresolved connection, invalid local path, ...) that maps
/// to <see cref="ExitCodes.Usage"/> rather than going through the server at all.</summary>
public sealed class CliUsageException(string message) : Exception(message);

/// <summary>Exit codes (contracts.md "CLI shapes", DS §11): 0 ok, 1 generic, 2 usage, 3 not found, 4 conflict,
/// 5 insufficient storage, 6 auth, 7 provider error.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Generic = 1;
    public const int Usage = 2;
    public const int NotFound = 3;
    public const int Conflict = 4;
    public const int InsufficientStorage = 5;
    public const int Auth = 6;
    public const int ProviderError = 7;

    /// <summary>Maps a <see cref="PspsApiException.Code"/> (FS §15) to an exit code.</summary>
    public static int From(PspsApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception.Code switch
        {
            "NotFound" or "BlobNotFound" => NotFound,
            "AlreadyExists" or "Conflict" or "PreconditionFailed" or "PartitionReadOnly" or "JobConflict" => Conflict,
            "InsufficientStorage" => InsufficientStorage,
            "Unauthorized" or "Forbidden" => Auth,
            "ProviderError" or "PartitionUnavailable" => ProviderError,
            "InvalidPath" or "Validation" or "LengthRequired" or "RangeNotSatisfiable" => Usage,
            "ChecksumMismatch" => Generic,
            _ => Generic,
        };
    }
}
