using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Polly.CircuitBreaker;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.S3;

/// <summary>Maps AWS SDK and transport exceptions to <see cref="StorageException"/> subtypes (DS §5.4).
/// The single place every S3 call routes its failures through — an SDK type must never escape the adapter.
///
/// <para>Messages name the operation and the provider's error code only. They never carry the request's
/// credentials, the signed URL or the <c>Authorization</c> header, and for authentication failures they
/// omit the provider message too, because AWS echoes the canonical request (which contains the access key
/// id, a secret config field) into <c>SignatureDoesNotMatch</c> bodies.</para></summary>
internal static class S3Errors
{
    private const string Provider = "s3";

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "NoSuchKey", "NotFound", "NoSuchUpload",
    };

    private static readonly HashSet<string> AuthCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AccessDenied", "InvalidAccessKeyId", "SignatureDoesNotMatch", "ExpiredToken", "InvalidToken",
    };

    private static readonly HashSet<string> RateLimitCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SlowDown", "TooManyRequests", "RequestLimitExceeded", "Throttling", "ThrottlingException",
    };

    private static readonly HashSet<string> QuotaCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "QuotaExceeded", "InsufficientStorage", "ServiceQuotaExceeded", "ServiceQuotaExceededException", "storage_cap_exceeded",
    };

    private static readonly HashSet<string> UnavailableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RequestTimeout", "RequestTimeTooSkewed", "InternalError", "ServiceUnavailable",
    };

    public static StorageException Map(Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            StorageException storage => storage,
            AmazonS3Exception s3 => MapService(s3.ErrorCode, s3.StatusCode, s3.Message, operation, s3),
            BrokenCircuitException => new StorageUnavailableException(Provider, $"{operation} failed: the provider circuit is open.", inner: ex),
            AmazonServiceException service => MapService(service.ErrorCode, service.StatusCode, service.Message, operation, service),
            HttpRequestException or IOException or TaskCanceledException or OperationCanceledException =>
                new StorageUnavailableException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: ex),
            _ => new StorageException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: ex),
        };
    }

    /// <summary>Whether the pipeline may retry a failure. Only ever applied to requests without a body: the
    /// body stream is not seekable, so a <c>PutObject</c>/<c>UploadPart</c> can never be replayed (DS §5.3,
    /// plan ruling). An already-open circuit is not a retry candidate — retrying it just burns attempts.</summary>
    public static bool IsRetryable(Exception ex) =>
        ex is not BrokenCircuitException && Map(ex, "probe") is StorageRateLimitedException or StorageUnavailableException;

    private static StorageException MapService(string? code, HttpStatusCode status, string? message, string operation, Exception inner)
    {
        var statusCode = (int)status;
        var providerStatus = statusCode == 0 ? null : (int?)statusCode;

        if (string.Equals(code, "NoSuchBucket", StringComparison.OrdinalIgnoreCase))
        {
            return new StorageUnavailableException(Provider, $"{operation} failed: bucket does not exist.", providerStatus, message, inner);
        }

        if (code is not null && AuthCodes.Contains(code))
        {
            return new StorageAuthException(Provider, $"{operation} failed: {code}.", providerStatus, providerMessage: null, inner);
        }

        if (code is not null && NotFoundCodes.Contains(code))
        {
            return new StorageNotFoundException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        if (code is not null && RateLimitCodes.Contains(code))
        {
            return new StorageRateLimitedException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        if (code is not null && QuotaCodes.Contains(code))
        {
            return new StorageQuotaExceededException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        if (code is not null && UnavailableCodes.Contains(code))
        {
            return new StorageUnavailableException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        return statusCode switch
        {
            401 or 403 => new StorageAuthException(Provider, $"{operation} failed: HTTP {statusCode}.", providerStatus, providerMessage: null, inner),
            404 => new StorageNotFoundException(Provider, $"{operation} failed: HTTP 404.", providerStatus, message, inner),
            429 or 503 => new StorageRateLimitedException(Provider, $"{operation} failed: HTTP {statusCode}.", providerStatus, message, inner),
            507 => new StorageQuotaExceededException(Provider, $"{operation} failed: HTTP 507.", providerStatus, message, inner),
            500 or 502 or 504 => new StorageUnavailableException(Provider, $"{operation} failed: HTTP {statusCode}.", providerStatus, message, inner),
            // A service exception without a status never reached the service (DNS, TLS, socket): transport.
            0 => new StorageUnavailableException(Provider, $"{operation} failed: {inner.GetType().Name}.", providerStatus: null, message, inner),
            _ => new StorageException(Provider, $"{operation} failed{(code is null ? "" : $": {code}")}.", providerStatus, message, inner),
        };
    }
}
