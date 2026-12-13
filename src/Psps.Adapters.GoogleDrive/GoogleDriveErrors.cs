using System.Globalization;
using System.Net;
using System.Text.Json;
using Google;
using Google.Apis.Auth.OAuth2.Responses;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Maps Google client-library and transport exceptions to <see cref="StorageException"/> subtypes
/// (DS §5.4). The single place every Drive call routes its failures through — a Google SDK type must never
/// escape the adapter.
///
/// <para>Drive says WHY it refused in <c>error.errors[].reason</c>, and the reason matters more than the
/// status: a 403 is a rate limit (<c>userRateLimitExceeded</c>), a full account
/// (<c>storageQuotaExceeded</c>) or a real permission problem depending only on it, and those three want
/// three different reactions from Core. The reason is therefore consulted first and the status is the
/// fallback.</para>
///
/// <para>Messages name the operation and the reason. A provider message is carried through
/// <see cref="Scrub"/> first: Drive itself does not echo credentials, but an error raised by a proxy, a
/// captive portal or a mis-set <c>Authorization</c> header can, and a bearer token in a log is a bearer
/// token leaked.</para></summary>
internal static class GoogleDriveErrors
{
    internal const string Provider = "gdrive";

    /// <summary>Marks a mapped <see cref="StorageAuthException"/> that no retry and no re-run can fix,
    /// set in <see cref="Exception.Data"/> so it survives the exception being rethrown and re-inspected.
    /// <c>invalid_grant</c> carries it: the refresh token has been revoked, expired (a Google Cloud project
    /// still in "testing" hands out 7-day tokens) or belongs to a deleted account, and the only cure is the
    /// user re-running the OAuth flow. Core uses it to say "re-authorise" rather than "try again later".</summary>
    internal const string PermanentAuthKey = "psps.gdrive.permanentAuthFailure";

    private const string WithheldMessage = "(provider message withheld: it contained a credential)";

    private static readonly HashSet<string> RateLimitReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "rateLimitExceeded", "userRateLimitExceeded", "dailyLimitExceeded", "sharingRateLimitExceeded",
        "activeItemCreationLimitExceeded", "tooManyRequests",
    };

    private static readonly HashSet<string> QuotaReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "storageQuotaExceeded", "quotaExceeded", "numChildrenInNonRootLimitExceeded", "teamDriveFileLimitExceeded",
    };

    private static readonly HashSet<string> NotFoundReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "notFound", "fileNotFound",
    };

    private static readonly HashSet<string> AuthReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "authError", "unauthorized", "forbidden", "insufficientPermissions", "insufficientFilePermissions",
        "appNotAuthorizedToFile", "domainPolicy", "cannotModifyInheritedTeamDrivePermission",
    };

    private static readonly HashSet<string> ConflictReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "duplicate", "conflict",
    };

    private static readonly HashSet<string> UnavailableReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "backendError", "internalError", "transientError",
    };

    /// <summary>Fragments that mark a message as carrying a credential. Matching one drops the message
    /// whole rather than editing it: a partial redaction is a guess, and half a bearer token in a log is
    /// still more than belongs there.</summary>
    private static readonly string[] CredentialMarkers =
    [
        "Bearer ", "Authorization", "access_token", "refresh_token", "client_secret", "ya29.", "1//0",
    ];

    /// <summary>Turns anything thrown under a Drive call into the <see cref="StorageException"/> the
    /// contract allows out of an adapter.</summary>
    public static StorageException Map(Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is StorageException storage)
        {
            return storage;
        }

        // A token refresh failure can surface wrapped: the credential runs inside the client library's
        // message handler, and ClientServiceRequest re-throws what the handler raised as a GoogleApiException
        // whose inner exception is the real one. Unwrap before anything else, because the wrapper carries no
        // status and would otherwise map to a generic failure.
        if (Find<TokenResponseException>(ex) is { } token)
        {
            return MapToken(token, operation);
        }

        return ex switch
        {
            // A Google exception carrying no status did not come from a response the service REFUSED: it is
            // the library failing to read a response it did get — a 2xx whose body is not Drive's JSON, which
            // is the captive portal / proxy error page the scrubber exists for. The request happened and the
            // answer was unusable, so it is a plain failure (502, not retryable) rather than an outage: for a
            // body-carrying call there is nothing a second attempt could send anyway.
            GoogleApiException { HttpStatusCode: 0 } unreadable => new StorageException(
                Provider,
                $"{operation} failed: the provider's response could not be read.",
                providerStatus: null,
                Scrub(unreadable.Message),
                SafeInner(unreadable)),
            GoogleApiException api => MapService(
                (int)api.HttpStatusCode,
                Reason(api),
                api.Error?.Message ?? api.Message,
                operation,
                api),
            BrokenCircuitException => new StorageUnavailableException(Provider, $"{operation} failed: the provider circuit is open.", inner: ex),

            // Local backpressure, not a provider failure: either this process already has more Drive work
            // queued than the adapter agreed to hold, or the OAuth client's token bucket is empty and its
            // queue is full (DS §5.3, §7.3). Rate-limited is the honest answer — the caller may come back —
            // and the operation is left out of the message: nothing about the request was wrong.
            RateLimiterRejectedException => new StorageRateLimitedException(Provider, "Google Drive request queue is full", inner: ex),
            HttpRequestException or IOException or TaskCanceledException or OperationCanceledException =>
                new StorageUnavailableException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
            _ => new StorageException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
        };
    }

    /// <summary>The mapping for a raw HTTP response — the <c>alt=media</c> download and the multipart and
    /// resumable uploads go over the authenticated <see cref="HttpClient"/> rather than through a generated
    /// request, so they have a response, not an exception. The body is Drive's usual
    /// <c>{"error":{"code":…,"message":"…","errors":[{"reason":"…"}]}}</c>; anything else is used as a plain
    /// message.</summary>
    public static StorageException MapResponse(HttpStatusCode status, string? body, string operation)
    {
        var (reason, message) = ParseErrorBody(body);
        return MapService((int)status, reason, message, operation, sdkException: null);
    }

    /// <summary>The mapping for a response to a request against a RESUMABLE SESSION URI. Identical to
    /// <see cref="MapResponse"/> except for <c>404</c>/<c>410</c>, which on a session URI never mean "no such
    /// object": they mean the session itself is gone — expired (Drive keeps one for a week), cancelled, or
    /// already completed. Nobody can resume it, so it is <see cref="StorageSessionLostException"/> rather
    /// than a not-found, and Core tears the upload down and answers 410 <c>UploadExpired</c> (DS §6.2).</summary>
    public static StorageException MapSessionResponse(HttpStatusCode status, string? body, string operation)
    {
        if (status is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
        {
            return MapResponse(status, body, operation);
        }

        var (_, message) = ParseErrorBody(body);
        return new StorageSessionLostException(
            Provider,
            $"{operation} failed: the provider no longer knows this upload session.",
            (int)status,
            Scrub(message));
    }

    /// <summary>Turns a failed raw response into the adapter's exception, reading the provider's message out
    /// of the body first. Does NOT dispose the response — the caller owns it.</summary>
    public static Task<StorageException> FromResponseAsync(HttpResponseMessage response, string operation, CancellationToken ct) =>
        ReadAndMapAsync(response, operation, MapResponse, ct);

    /// <inheritdoc cref="FromResponseAsync"/>
    /// <summary>The same, for a request against a resumable session URI (see
    /// <see cref="MapSessionResponse"/>).</summary>
    public static Task<StorageException> FromSessionResponseAsync(HttpResponseMessage response, string operation, CancellationToken ct) =>
        ReadAndMapAsync(response, operation, MapSessionResponse, ct);

    private static async Task<StorageException> ReadAndMapAsync(
        HttpResponseMessage response,
        string operation,
        Func<HttpStatusCode, string?, string, StorageException> map,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(map);

        string? body = null;

        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A body we cannot read tells us nothing; the status still does.
        }

        return map(response.StatusCode, body, operation);
    }

    /// <summary>Whether the pipeline may retry a failure. Only ever applied to requests without a body: the
    /// caller's content stream is forward-only, so a multipart POST or a resumable chunk can never be
    /// replayed (DS §5.3).
    ///
    /// <para>An already-open circuit is not a retry candidate — retrying it just burns attempts — and
    /// neither is a permanently failed credential: every attempt would present the same dead refresh token.
    /// A full queue maps to <see cref="StorageRateLimitedException"/> and so answers "yes" here, which is
    /// right for the CALLER, but <see cref="GoogleDrivePipeline"/> still never retries it inside the
    /// adapter, because a queue that is full stays full for as long as this call would sit in the
    /// ladder.</para></summary>
    public static bool IsRetryable(Exception ex)
    {
        if (ex is BrokenCircuitException)
        {
            return false;
        }

        var mapped = Map(ex, "probe");
        return mapped is StorageRateLimitedException or StorageUnavailableException
            && !mapped.Data.Contains(PermanentAuthKey);
    }

    /// <summary>Drops a provider message that carries a credential. Internal so the adapter can run a
    /// response body it is about to surface through the same filter.</summary>
    internal static string? Scrub(string? message) =>
        CarriesCredential(message) ? WithheldMessage : message;

    private static bool CarriesCredential(string? message) =>
        message is not null && Array.Exists(CredentialMarkers, marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>The SDK exception is normally carried as the inner exception, but not when its message
    /// carries a credential: <see cref="Exception.ToString"/> prints the inner exception, and
    /// <c>ToString</c> is what a logger writes — so keeping it would put the bearer token in the log that
    /// the scrubbed <see cref="StorageException.ProviderMessage"/> just kept out of the API. The
    /// <c>GoogleApiException</c> quotes the whole error body, so its message carries whatever the body
    /// did.</summary>
    private static Exception? SafeInner(Exception? ex) =>
        ex is null || CarriesCredential(ex.Message) ? null : ex;

    private static StorageException MapToken(TokenResponseException ex, string operation)
    {
        var code = ex.Error?.Error;
        var status = ex.StatusCode is { } statusCode ? (int)statusCode : (int?)null;
        var message = Scrub(ex.Error?.ErrorDescription);

        var auth = new StorageAuthException(
            Provider,
            $"{operation} failed: the account's credentials were refused ({code ?? "token error"}).",
            status,
            message,
            inner: null);

        if (string.Equals(code, "invalid_grant", StringComparison.Ordinal))
        {
            auth.Data[PermanentAuthKey] = true;
        }

        return auth;
    }

    private static StorageException MapService(int status, string? reason, string? rawMessage, string operation, Exception? sdkException)
    {
        var providerStatus = status == 0 ? null : (int?)status;
        var message = Scrub(rawMessage);
        var inner = SafeInner(sdkException);
        var label = reason is { Length: > 0 } ? reason : $"HTTP {status.ToString(CultureInfo.InvariantCulture)}";

        if (reason is { Length: > 0 })
        {
            if (RateLimitReasons.Contains(reason))
            {
                return new StorageRateLimitedException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }

            if (QuotaReasons.Contains(reason))
            {
                return new StorageQuotaExceededException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }

            if (NotFoundReasons.Contains(reason))
            {
                return new StorageNotFoundException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }

            if (ConflictReasons.Contains(reason))
            {
                return new StorageConflictException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }

            if (AuthReasons.Contains(reason))
            {
                return new StorageAuthException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }

            if (UnavailableReasons.Contains(reason))
            {
                return new StorageUnavailableException(Provider, $"{operation} failed: {reason}.", providerStatus, message, inner);
            }
        }

        return status switch
        {
            401 or 403 => new StorageAuthException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
            404 => new StorageNotFoundException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
            409 => new StorageConflictException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
            429 => new StorageRateLimitedException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
            507 => new StorageQuotaExceededException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
            500 or 502 or 503 or 504 => new StorageUnavailableException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),

            // A Google exception without a status never reached Google (DNS, TLS, socket): transport.
            0 => new StorageUnavailableException(Provider, $"{operation} failed: no response from the provider.", providerStatus: null, message, inner),
            _ => new StorageException(Provider, $"{operation} failed: {label}.", providerStatus, message, inner),
        };
    }

    private static string? Reason(GoogleApiException ex)
    {
        foreach (var error in ex.Error?.Errors ?? [])
        {
            if (error.Reason is { Length: > 0 } reason)
            {
                return reason;
            }
        }

        return null;
    }

    private static (string? Reason, string? Message) ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object)
            {
                return (null, body);
            }

            string? reason = null;
            if (error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in errors.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object &&
                        entry.TryGetProperty("reason", out var value) &&
                        value.ValueKind == JsonValueKind.String)
                    {
                        reason = value.GetString();
                        break;
                    }
                }
            }

            var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : body;

            return (reason, message);
        }
        catch (JsonException)
        {
            return (null, body);
        }
    }

    /// <summary>The first <typeparamref name="T"/> in an exception's inner chain, itself included.</summary>
    private static T? Find<T>(Exception ex)
        where T : Exception
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var nested in aggregate.InnerExceptions)
                {
                    if (Find<T>(nested) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }
}
