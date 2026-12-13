namespace Psps.Core.Abstractions.Storage;

/// <summary>Base type adapters throw for provider-side failures (DS §5.4). Never includes credentials.</summary>
public class StorageException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string Provider { get; } = provider;

    public int? ProviderStatus { get; } = providerStatus;

    public string? ProviderMessage { get; } = providerMessage;
}

/// <summary>Object/folder absent. Core reaction: 404 / mark missing.</summary>
public sealed class StorageNotFoundException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>Name conflict on create. Core reaction: retry with lookup; 409.</summary>
public sealed class StorageConflictException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>Provider says full. Core reaction: placement fallback, shrink capacity.</summary>
public sealed class StorageQuotaExceededException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>401/403 credential problem. Core reaction: unreachable + auth_failure.</summary>
public sealed class StorageAuthException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>After retries exhausted. Core reaction: 503 ProviderError retryable=true.</summary>
public sealed class StorageRateLimitedException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>Network / 5xx after retries. Core reaction: as rate-limited, opens the breaker.</summary>
public sealed class StorageUnavailableException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>Capability missing. Core reaction: takes the fallback path.</summary>
public sealed class StorageNotSupportedException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);

/// <summary>The provider dropped a resumable upload session (the session URI expired, or the provider no
/// longer knows it). Core reaction: the session cannot be resumed by anyone, so it is torn down and the
/// client is told to start again — 410 <c>UploadExpired</c> on REST, <c>NoSuchUpload</c> on S3.</summary>
public sealed class StorageSessionLostException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null)
    : StorageException(provider, message, providerStatus, providerMessage, inner);
