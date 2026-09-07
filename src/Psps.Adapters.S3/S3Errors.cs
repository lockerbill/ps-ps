using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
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

    /// <summary>Failures a retry cannot fix even though they look transient. Clock skew
    /// (<c>RequestTimeTooSkewed</c>) is the case that matters: the signature is rejected because this host's
    /// clock is wrong, and every retry re-signs with the same wrong clock.</summary>
    private static readonly HashSet<string> PermanentCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RequestTimeTooSkewed",
    };

    private static readonly HashSet<string> UnavailableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RequestTimeout", "InternalError", "ServiceUnavailable",
    };

    /// <summary>Fragments that mark a provider body as an echo of the signed request. AWS answers a
    /// signature failure by quoting the canonical request and the <c>Authorization</c> header back at the
    /// caller, both of which contain the access key id — a secret config field.</summary>
    private static readonly string[] CredentialMarkers =
    [
        "Credential=", "Authorization", "AWS4-HMAC-SHA256", "X-Amz-Signature", "AWSAccessKeyId", "x-amz-security-token",
    ];

    private const string WithheldMessage = "(provider message withheld: it echoed the signed request)";

    /// <summary>Marks a mapped <see cref="StorageUnavailableException"/> that a retry can never fix, set in
    /// <see cref="Exception.Data"/> so it survives the exception being rethrown and re-inspected. Only
    /// <c>NoSuchBucket</c> carries it today: the bucket is gone, the object is unreachable, and Core has to
    /// treat that as a provider outage (so the upload falls back and the health row records it) — but there
    /// is nothing about it a second attempt could change.</summary>
    private const string PermanentUnavailableKey = "psps.s3.permanentlyUnavailable";

    public static StorageException Map(Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(ex);

        return ex switch
        {
            StorageException storage => storage,
            AmazonS3Exception s3 => MapService(s3.ErrorCode, s3.StatusCode, s3.Message, operation, s3),
            BrokenCircuitException => new StorageUnavailableException(Provider, $"{operation} failed: the provider circuit is open.", inner: ex),
            // Local backpressure, not a provider failure: this process already has more S3 work queued than
            // the adapter agreed to hold (DS §5.3). Rate-limited is the honest answer — the caller may come
            // back — and the operation is deliberately left out of the message: nothing about the request
            // was wrong.
            RateLimiterRejectedException => new StorageRateLimitedException(Provider, "S3 request queue is full", inner: ex),
            AmazonServiceException service => MapService(service.ErrorCode, service.StatusCode, service.Message, operation, service),
            HttpRequestException or IOException or TaskCanceledException or OperationCanceledException =>
                new StorageUnavailableException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
            _ => new StorageException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
        };
    }

    /// <summary>Whether the pipeline may retry a failure. Only ever applied to requests without a body: the
    /// body stream is not seekable, so a <c>PutObject</c>/<c>UploadPart</c> can never be replayed (DS §5.3,
    /// plan ruling). An already-open circuit is not a retry candidate — retrying it just burns attempts.
    ///
    /// <para>A full request queue maps to <see cref="StorageRateLimitedException"/> and so answers "yes"
    /// here, which is right for Core and for the S3 surface (both treat it as a <c>SlowDown</c> the client
    /// may come back from). <see cref="S3Pipeline"/> still never retries it INSIDE the adapter, because a
    /// queue that is full stays full for as long as this call would sit in the ladder.</para>
    ///
    /// <para>Says nothing about the caller's own cancellation, which is not a failure of anything:
    /// <see cref="S3Pipeline"/> screens that out before asking, because it — unlike this method — knows the
    /// caller's token. A cancellation the caller did NOT ask for is the SDK's request timeout and stays
    /// retryable.</para>
    ///
    /// <para><see cref="S3Pipeline"/> asks this same question for the CIRCUIT BREAKER as well as the retry,
    /// so a "no" here also keeps the failure out of the breaker's window — and for a missing bucket that is
    /// deliberate. Every call against a bucket that does not exist would fail, so counting them would trip
    /// the breaker and then answer <c>BrokenCircuitException</c> for the whole break duration, hiding the
    /// real reason behind a generic one. The partition is marked unreachable by FS §4.3's three-strikes
    /// health rule instead, which says what actually happened.</para></summary>
    public static bool IsRetryable(Exception ex)
    {
        if (ex is BrokenCircuitException)
        {
            return false;
        }

        var mapped = Map(ex, "probe");
        return mapped is StorageRateLimitedException or StorageUnavailableException
            && !mapped.Data.Contains(PermanentUnavailableKey);
    }

    private static StorageException MapService(string? code, HttpStatusCode status, string? rawMessage, string operation, Exception sdkException)
    {
        var statusCode = (int)status;
        var providerStatus = statusCode == 0 ? null : (int?)statusCode;
        var message = Scrub(rawMessage);
        var inner = SafeInner(sdkException);

        if (string.Equals(code, "NoSuchBucket", StringComparison.OrdinalIgnoreCase))
        {
            var missing = new StorageUnavailableException(Provider, $"{operation} failed: bucket does not exist.", providerStatus, message, inner);
            missing.Data[PermanentUnavailableKey] = true;
            return missing;
        }

        if (code is not null && AuthCodes.Contains(code))
        {
            return AuthFailure(operation, code, providerStatus);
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

        if (code is not null && PermanentCodes.Contains(code))
        {
            return new StorageException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        if (code is not null && UnavailableCodes.Contains(code))
        {
            return new StorageUnavailableException(Provider, $"{operation} failed: {code}.", providerStatus, message, inner);
        }

        return statusCode switch
        {
            401 or 403 => AuthFailure(operation, $"HTTP {statusCode}", providerStatus),
            404 => new StorageNotFoundException(Provider, $"{operation} failed: HTTP 404.", providerStatus, message, inner),
            429 or 503 => new StorageRateLimitedException(Provider, $"{operation} failed: HTTP {statusCode}.", providerStatus, message, inner),
            507 => new StorageQuotaExceededException(Provider, $"{operation} failed: HTTP 507.", providerStatus, message, inner),
            500 or 502 or 504 => new StorageUnavailableException(Provider, $"{operation} failed: HTTP {statusCode}.", providerStatus, message, inner),
            // A service exception without a status never reached the service (DNS, TLS, socket): transport.
            0 => new StorageUnavailableException(Provider, $"{operation} failed: {sdkException.GetType().Name}.", providerStatus: null, message, inner),
            _ => new StorageException(Provider, $"{operation} failed{(code is null ? "" : $": {code}")}.", providerStatus, message, inner),
        };
    }

    /// <summary>An authentication failure names the provider's error code and the status, and nothing else
    /// — no provider message and, deliberately, no inner exception. AWS answers <c>SignatureDoesNotMatch</c>
    /// (and sometimes <c>AccessDenied</c>) by quoting the canonical request and the <c>Authorization</c>
    /// header back at the caller, both of which contain the access key id, a secret config field.
    /// <see cref="Exception.ToString"/> prints the inner exception and <c>ToString</c> is what
    /// <c>PspsExceptionHandler</c> logs, so carrying the SDK exception here would put that echo in the log
    /// even though the API response never shows it. The status and code are enough to diagnose a credential
    /// problem; the body never is.</summary>
    private static StorageAuthException AuthFailure(string operation, string code, int? providerStatus) =>
        new(Provider, $"{operation} failed: {code}.", providerStatus, providerMessage: null, inner: null);

    private static bool EchoesTheSignedRequest(string? message) =>
        message is not null && Array.Exists(CredentialMarkers, marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>A benign provider message is worth keeping — it is the only clue about what the provider
    /// objected to — but one that quotes the signed request is dropped whole rather than pattern-edited: a
    /// partial redaction is a guess, and the access key id is a secret.</summary>
    private static string? Scrub(string? message) =>
        EchoesTheSignedRequest(message) ? WithheldMessage : message;

    /// <summary>The SDK exception is normally carried as the inner exception, but not when its message
    /// echoes the signed request: <see cref="Exception.ToString"/> prints the inner exception, and
    /// <c>ToString</c> is what a logger writes — so keeping it would put the access key id in the log the
    /// scrubbed <see cref="StorageException.ProviderMessage"/> just kept out of the API.</summary>
    private static Exception? SafeInner(Exception ex) =>
        EchoesTheSignedRequest(ex.Message) ? null : ex;
}
