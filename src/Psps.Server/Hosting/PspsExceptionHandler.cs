using System.Globalization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Index;
using Psps.Server.Api.Json;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>Maps every exception the endpoints can throw to the FS §15 error envelope, per contracts.md
/// "Errors". An <see cref="OperationCanceledException"/> tied to a client-aborted request writes nothing (the
/// client is already gone); anything not recognised below is logged at Error and returned as
/// <c>500 Internal</c> without leaking its message.</summary>
public sealed class PspsExceptionHandler(ILogger<PspsExceptionHandler> log) : IExceptionHandler
{
    /// <summary>FS §15: the index was too busy to take a write within its busy timeout (DS §4).</summary>
    private const string IndexBusyCode = "IndexBusy";

    private static readonly IReadOnlyDictionary<string, object?> RetryableDetails =
        new Dictionary<string, object?> { ["retryable"] = true };

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            return true;
        }

        var (status, code, message, details) = Map(exception);

        if (status == StatusCodes.Status500InternalServerError)
        {
            log.LogError(exception, "Unhandled exception for request {RequestId}", httpContext.TraceIdentifier);
        }
        else if (status == StatusCodes.Status502BadGateway)
        {
            // The envelope says only "provider error" (see Map): a provider's own message can carry an
            // absolute filesystem path, a bucket key or another internal detail, and the response body is
            // the one place that must not. The full message goes to the log, keyed by the request id the
            // client is given, so it is still one grep away.
            log.LogError(exception, "Provider error for request {RequestId}", httpContext.TraceIdentifier);
        }
        else if (exception is StorageConflictException)
        {
            // A provider refused a name the client asked for (FS §15, ADR-0025): the client's to resolve, not
            // an outage, so a Warning rather than an Error — but still logged, because it means Core's own
            // case guard did not see the collision coming (something on the provider the index does not know).
            log.LogWarning(exception, "Provider conflict for request {RequestId}", httpContext.TraceIdentifier);
        }
        else if (code == IndexBusyCode)
        {
            // The client is told to retry; the log keeps the fact that a write waited out the busy timeout,
            // which is worth seeing if it happens more than now and then.
            log.LogWarning(exception, "Index busy for request {RequestId}", httpContext.TraceIdentifier);
        }

        httpContext.Response.StatusCode = status;
        httpContext.Response.ContentType = "application/json; charset=utf-8";
        httpContext.Response.Headers[RequestIdMiddleware.HeaderName] = httpContext.TraceIdentifier;

        if (exception is RateLimitedException rateLimited)
        {
            httpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(rateLimited.RetryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }
        else if (code == IndexBusyCode)
        {
            httpContext.Response.Headers.RetryAfter = "1";
        }

        if (status == StatusCodes.Status416RangeNotSatisfiable &&
            details is not null &&
            details.TryGetValue("size", out var sizeValue) &&
            sizeValue is not null)
        {
            httpContext.Response.Headers.ContentRange = $"bytes */{sizeValue}";
        }

        var body = new ErrorEnvelopeJson(new ErrorBodyJson(code, message, details, httpContext.TraceIdentifier));
        await httpContext.Response.WriteAsJsonAsync(body, PspsJsonOptions.Web, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static (int Status, string Code, string Message, IReadOnlyDictionary<string, object?>? Details) Map(Exception exception) => exception switch
    {
        LengthRequiredException e => (StatusCodes.Status411LengthRequired, e.Code, e.Message, e.Details),
        NotFoundException e => (StatusCodes.Status404NotFound, e.Code, e.Message, e.Details),
        BlobNotFoundException e => (StatusCodes.Status404NotFound, e.Code, e.Message, e.Details),
        AlreadyExistsException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        ConflictException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        PartitionReadOnlyException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        JobConflictException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        // A migration lost a race with another writer: the caller may simply ask again (FS §9).
        MigrationSupersededException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        PartOutOfOrderException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        UploadCorruptedException e => (StatusCodes.Status409Conflict, e.Code, e.Message, e.Details),
        PreconditionFailedException e => (StatusCodes.Status412PreconditionFailed, e.Code, e.Message, e.Details),
        UploadExpiredException e => (StatusCodes.Status410Gone, e.Code, e.Message, e.Details),
        RangeNotSatisfiableException e => (StatusCodes.Status416RangeNotSatisfiable, e.Code, e.Message, e.Details),
        ChecksumMismatchException e => (422, e.Code, e.Message, e.Details),
        // Content that did not hash to what the index records — the same answer as a client checksum
        // mismatch, because it is the same fact seen from the other side (FS §9).
        IntegrityException e => (422, e.Code, e.Message, e.Details),
        InsufficientStorageException e => (507, e.Code, e.Message, e.Details),
        PartitionUnavailableException e => (StatusCodes.Status503ServiceUnavailable, e.Code, e.Message, e.Details),
        UnauthorizedException e => (StatusCodes.Status401Unauthorized, e.Code, e.Message, e.Details),
        // The share endpoint's IP/token limits and the per-token password lockout (DS §9.4); Retry-After is
        // written above, from the exception's own interval.
        RateLimitedException e => (StatusCodes.Status429TooManyRequests, e.Code, e.Message, e.Details),
        ForbiddenException e => (StatusCodes.Status403Forbidden, e.Code, e.Message, e.Details),
        // InvalidPath, Validation, RuleValidation and any future PspsException not called out above (FS §15
        // codes are non-exhaustive) all default to 400 with their own code — a domain exception is never
        // demoted to an opaque 500.
        PspsException e => (StatusCodes.Status400BadRequest, e.Code, e.Message, e.Details),
        StorageRateLimitedException e => (StatusCodes.Status503ServiceUnavailable, "ProviderError", e.Message, ProviderDetails(e, retryable: true)),
        StorageUnavailableException e => (StatusCodes.Status503ServiceUnavailable, "ProviderError", e.Message, ProviderDetails(e, retryable: true)),
        StorageNotFoundException e => (StatusCodes.Status404NotFound, "NotFound", e.Message, null),
        // FS §15 / ADR-0025: a provider refusing a name — most often one that differs only by letter case
        // from an existing object on a case-insensitive provider — is a conflict, the same answer Core's own
        // case guard gives. The adapters word these messages themselves and keep paths and tokens out of them.
        // A provider lock (OneDrive's 423: a checked-out item) is a conflict too, but a transient one: the
        // same request can succeed once the lock is released, so it is retryable (ADR-0031).
        StorageConflictException e => (StatusCodes.Status409Conflict, "Conflict", e.Message, ProviderDetails(e, retryable: e.ProviderStatus == StatusCodes.Status423Locked)),
        // Deliberately NOT e.Message: a base StorageException's message is the provider's/BCL's own text and
        // can contain absolute paths or keys. Everything the client can act on is in details; the full
        // message is logged against the same request id (see TryHandleAsync).
        StorageException e => (StatusCodes.Status502BadGateway, "ProviderError", "provider error", ProviderDetails(e, retryable: false)),
        // Kestrel throws this at 413 when a request exceeds an endpoint's RequestSizeLimitAttribute (see
        // EndpointFilterExtensions.WithJsonBodySizeLimit) and at other statuses for assorted malformed-request
        // conditions (bad Content-Length, invalid headers, ...) — only the former gets its own FS §15 code.
        BadHttpRequestException e when e.StatusCode == StatusCodes.Status413PayloadTooLarge =>
            (StatusCodes.Status413PayloadTooLarge, "PayloadTooLarge", e.Message, null),
        BadHttpRequestException e => (e.StatusCode, "Validation", e.Message, null),
        // DS §4 / ADR-0035: an index write that waited out the busy timeout and still found the write lock
        // taken. Nothing changed and the same request goes through once the lock is free, so a retryable 503
        // (with Retry-After, written above) rather than an opaque 500.
        _ when SqliteBusy.Is(exception) => (StatusCodes.Status503ServiceUnavailable, IndexBusyCode, "the index is busy; retry the request", RetryableDetails),
        _ => (StatusCodes.Status500InternalServerError, "Internal", "internal error", null),
    };

    private static IReadOnlyDictionary<string, object?> ProviderDetails(StorageException exception, bool retryable) =>
        new Dictionary<string, object?>
        {
            ["provider"] = exception.Provider,
            ["providerStatus"] = exception.ProviderStatus,
            ["retryable"] = retryable,
        };
}
