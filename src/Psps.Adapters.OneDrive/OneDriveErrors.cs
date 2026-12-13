using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.OneDrive;

/// <summary>Maps Microsoft Graph and transport failures to <see cref="StorageException"/> subtypes
/// (DS §5.4). The single place every OneDrive call routes its failures through — a raw HTTP or JSON
/// exception must never escape the adapter.
///
/// <para>Graph says WHY it refused in <c>error.code</c>, and the code matters more than the status: a 403
/// is <c>accessDenied</c> (a real permission problem) or <c>quotaLimitReached</c> (a full drive) depending
/// only on it, and those two want different reactions from Core. The code is therefore consulted first and
/// the status is the fallback.</para>
///
/// <para>A throttled answer carries <c>Retry-After</c>, and Graph's own number beats any ladder the adapter
/// could invent. It is parked in <see cref="Exception.Data"/> under <see cref="RetryAfterKey"/> so it
/// survives the exception travelling up through Polly, where <see cref="OneDrivePipeline"/>'s delay
/// generator reads it back.</para>
///
/// <para>Messages name the operation and the code. A provider message is carried through
/// <see cref="Scrub"/> first: Graph itself does not echo credentials, but an error raised by a proxy, a
/// captive portal or a mis-set <c>Authorization</c> header can, and a bearer token in a log is a bearer
/// token leaked.</para></summary>
internal static class OneDriveErrors
{
    internal const string Provider = "onedrive";

    /// <summary>Marks a mapped <see cref="StorageAuthException"/> that no retry and no re-run can fix, set
    /// in <see cref="Exception.Data"/> so it survives the exception being rethrown and re-inspected.
    /// <c>invalid_grant</c> carries it: the refresh token has been revoked, has expired, or belongs to an
    /// account that is gone, and the only cure is the user re-running the OAuth flow. Core uses it to say
    /// "re-authorise" rather than "try again later" (FS §4.3).</summary>
    internal const string PermanentAuthKey = "psps.onedrive.permanentAuthFailure";

    /// <summary>Where a mapped exception carries the <see cref="TimeSpan"/> Graph's <c>Retry-After</c> asked
    /// for, read back by <see cref="OneDrivePipeline"/>.</summary>
    internal const string RetryAfterKey = "psps.onedrive.retryAfter";

    /// <summary>Where a mapped exception carries Graph's own <c>error.code</c>, for the one caller that has
    /// to tell two failures of the same STATUS apart: <c>EnsureFolderAsync</c> treats a <c>409
    /// nameAlreadyExists</c> as success and must let any other <c>409</c> surface. Read it through
    /// <see cref="CodeOf"/> and never to choose an exception type — that decision is made once, here.</summary>
    internal const string CodeKey = "psps.onedrive.errorCode";

    private const string WithheldMessage = "(provider message withheld: it contained a credential)";

    /// <summary>The Graph error codes the adapter reads, grouped by what Core has to do about them. Only
    /// codes Microsoft actually documents are listed — a made-up one never matches, so it would be dead
    /// weight that reads like a claim — and the status is the fallback for everything else.</summary>
    private static readonly HashSet<string> AuthCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "unauthenticated", "invalidAuthenticationToken", "tokenExpired", "accessDenied", "unauthorized",
    };

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "itemNotFound", "resourceNotFound", "notFound",
    };

    /// <summary><c>resourceLocked</c> belongs here rather than with the outages: the item exists and
    /// another writer (a checked-out SharePoint file) is holding it, which is a conflict the caller may
    /// resolve, not something a retry ladder would improve.</summary>
    private static readonly HashSet<string> ConflictCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "nameAlreadyExists", "resourceModified", "conflict", "resourceLocked",
    };

    private static readonly HashSet<string> QuotaCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "insufficientQuota", "quotaLimitReached", "storageLimitReached", "accountLimitReached",
    };

    private static readonly HashSet<string> RateLimitCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "activityLimitReached", "throttledRequest",
    };

    private static readonly HashSet<string> UnavailableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "serviceNotAvailable", "serverBusy", "generalException", "unknownError",
    };

    /// <summary>Fragments that mark a message as carrying a credential. Matching one drops the message whole
    /// rather than editing it: a partial redaction is a guess, and half a bearer token in a log is still
    /// more than belongs there. <c>eyJ</c> is the opening of every base64url JWT, which is what a Graph
    /// access token is.</summary>
    private static readonly string[] CredentialMarkers =
    [
        "Bearer ", "Authorization", "access_token", "refresh_token", "client_secret", "code_verifier", "eyJ",
    ];

    /// <summary>Turns anything thrown under a Graph call into the <see cref="StorageException"/> the
    /// contract allows out of an adapter.</summary>
    public static StorageException Map(Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is StorageException storage)
        {
            return storage;
        }

        // A token refusal can surface wrapped: RefreshTokenSource runs underneath whatever call needed a
        // token, and the transport may have re-thrown it. Unwrap before anything else, or a revoked grant
        // would map to a generic failure and lose its permanence marker.
        if (Find<RefreshTokenRefusedException>(ex) is { } refusal)
        {
            return MapTokenRefusal(refusal, operation);
        }

        return ex switch
        {
            BrokenCircuitException => new StorageUnavailableException(Provider, $"{operation} failed: the provider circuit is open.", inner: ex),

            // Local backpressure, not a provider failure: this process already has more OneDrive work queued
            // than the adapter agreed to hold (DS §5.3). Rate-limited is the honest answer — the caller may
            // come back — and the operation is left out of the message: nothing about the request was wrong.
            RateLimiterRejectedException => new StorageRateLimitedException(Provider, "OneDrive request queue is full", inner: ex),

            // A body that is not Graph's JSON. The request happened and the answer was unusable, so it is a
            // plain failure (502, not retryable) rather than an outage: for a body-carrying call there is
            // nothing a second attempt could send anyway.
            JsonException => new StorageException(
                Provider,
                $"{operation} failed: the provider's response could not be read.",
                providerStatus: null,
                Scrub(ex.Message),
                SafeInner(ex)),
            HttpRequestException or IOException or TaskCanceledException or OperationCanceledException =>
                new StorageUnavailableException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
            _ => new StorageException(Provider, $"{operation} failed: {ex.GetType().Name}.", inner: SafeInner(ex)),
        };
    }

    /// <summary>The mapping for a raw HTTP response: every Graph call the adapter makes goes over
    /// <see cref="HttpClient"/>, so a refusal is a response, not an exception. The body is Graph's usual
    /// <c>{"error":{"code":"…","message":"…"}}</c>; anything else is used as a plain message.</summary>
    public static StorageException MapResponse(HttpStatusCode status, string? body, string operation, TimeSpan? retryAfter = null)
    {
        var (code, message) = ParseErrorBody(body);
        return MapService((int)status, code, message, operation, retryAfter);
    }

    /// <summary>The mapping for a response to a request against an UPLOAD SESSION URL. Identical to
    /// <see cref="MapResponse"/> except for <c>404</c>/<c>410</c>, which on a session URL never mean "no
    /// such item": they mean the session itself is gone — expired, cancelled, or already completed. Nobody
    /// can resume it, so it is <see cref="StorageSessionLostException"/> rather than a not-found, and Core
    /// tears the upload down and answers 410 <c>UploadExpired</c> (DS §6.2).</summary>
    public static StorageException MapSessionResponse(HttpStatusCode status, string? body, string operation, TimeSpan? retryAfter = null)
    {
        if (status is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
        {
            return MapResponse(status, body, operation, retryAfter);
        }

        var (_, message) = ParseErrorBody(body);
        return new StorageSessionLostException(
            Provider,
            $"{operation} failed: the provider no longer knows this upload session.",
            (int)status,
            Scrub(message));
    }

    /// <summary>Turns a failed raw response into the adapter's exception. The wall clock and the default
    /// error-body cap — good enough for a test that maps a response by hand, never for a live call, which
    /// goes through the <see cref="TimeProvider"/>/cap overload below with the owning
    /// <see cref="OneDriveClient"/>'s own values.</summary>
    public static Task<StorageException> FromResponseAsync(HttpResponseMessage response, string operation, CancellationToken ct) =>
        FromResponseAsync(response, operation, TimeProvider.System, OneDriveResilienceOptions.DefaultMaxErrorBodyBytes, ct);

    /// <summary>Turns a failed raw response into the adapter's exception, reading the provider's message and
    /// its <c>Retry-After</c> out of it first. Does NOT dispose the response — the caller owns it.
    ///
    /// <para><paramref name="timeProvider"/> is what an HTTP-date <c>Retry-After</c> is measured against —
    /// pass the same clock the owning <see cref="OneDriveClient"/> uses, or a fake clock in a test would move
    /// only part of the call. <paramref name="maxErrorBodyBytes"/> caps how much of the body is read: an
    /// error body is never the caller's own content, but a misbehaving proxy or gateway can still answer with
    /// megabytes of HTML, and mapping a failure must not buffer all of it (DS §7.4). Both are required and
    /// come before <paramref name="ct"/>, which stays last (DS conventions) — an overload, not a trailing
    /// default, is what lets a caller that only has a response and an operation name skip them.</para></summary>
    public static Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        TimeProvider timeProvider,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return ReadAndMapAsync(response, operation, MapResponse, timeProvider, maxErrorBodyBytes, ct);
    }

    /// <inheritdoc cref="FromResponseAsync(HttpResponseMessage, string, CancellationToken)"/>
    /// <summary>The same, for a request against an upload session URL (see
    /// <see cref="MapSessionResponse"/>).</summary>
    public static Task<StorageException> FromSessionResponseAsync(HttpResponseMessage response, string operation, CancellationToken ct) =>
        FromSessionResponseAsync(response, operation, TimeProvider.System, OneDriveResilienceOptions.DefaultMaxErrorBodyBytes, ct);

    /// <inheritdoc cref="FromResponseAsync(HttpResponseMessage, string, TimeProvider, int, CancellationToken)"/>
    /// <summary>The same, for a request against an upload session URL (see
    /// <see cref="MapSessionResponse"/>).</summary>
    public static Task<StorageException> FromSessionResponseAsync(
        HttpResponseMessage response,
        string operation,
        TimeProvider timeProvider,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return ReadAndMapAsync(response, operation, MapSessionResponse, timeProvider, maxErrorBodyBytes, ct);
    }

    /// <summary>Whether the pipeline may retry a failure. Only ever applied to requests without a body: the
    /// caller's content stream is forward-only, so a simple put or an upload fragment can never be replayed
    /// (DS §5.3).
    ///
    /// <para>An already-open circuit is not a retry candidate — retrying it just burns attempts. Neither is
    /// a failed credential, permanently failed or not: every auth failure maps to
    /// <see cref="StorageAuthException"/>, which is not in the set below, so <see cref="PermanentAuthKey"/>
    /// needs no separate test here — the marker rides only on that type, and Core reads it to choose
    /// between "re-authorise" and "try again later", not to decide whether the adapter retries.</para>
    ///
    /// <para>A full queue maps to <see cref="StorageRateLimitedException"/> and so answers "yes" here, which
    /// is right for the CALLER, but <see cref="OneDrivePipeline"/> still never retries it inside the
    /// adapter, because a queue that is full stays full for as long as this call would sit in the
    /// ladder.</para></summary>
    public static bool IsRetryable(Exception ex)
    {
        if (ex is BrokenCircuitException)
        {
            return false;
        }

        return Map(ex, "probe") is StorageRateLimitedException or StorageUnavailableException;
    }

    /// <summary>The wait Graph asked for, or null when the exception carries none.</summary>
    public static TimeSpan? RetryAfter(Exception? ex) =>
        ex?.Data[RetryAfterKey] as TimeSpan?;

    /// <summary>Graph's own <c>error.code</c>, or null when the failure carried none (a transport failure, a
    /// body that was not Graph's envelope).</summary>
    public static string? CodeOf(Exception? ex) =>
        ex?.Data[CodeKey] as string;

    /// <summary>Whether a failure is Graph saying THIS EXACT code.</summary>
    public static bool HasCode(Exception? ex, string code) =>
        string.Equals(CodeOf(ex), code, StringComparison.OrdinalIgnoreCase);

    /// <summary>Drops a provider message that carries a credential. Internal so the adapter can run a
    /// response body it is about to surface through the same filter.</summary>
    internal static string? Scrub(string? message) =>
        CarriesCredential(message) ? WithheldMessage : message;

    private static async Task<StorageException> ReadAndMapAsync(
        HttpResponseMessage response,
        string operation,
        Func<HttpStatusCode, string?, string, TimeSpan?, StorageException> map,
        TimeProvider time,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(time);

        string? body = null;

        try
        {
            body = await ReadBoundedStringAsync(response.Content, maxErrorBodyBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A body we cannot read tells us nothing; the status still does.
        }

        return map(response.StatusCode, body, operation, RetryAfterOf(response, time));
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of a response's content as UTF-8 text. An error
    /// body is never the caller's own content, but a misbehaving proxy or gateway can still hand back
    /// megabytes of HTML, and mapping a failure must not buffer all of it (DS §7.4). What fits is still read
    /// and parsed as Graph's JSON when it is one; a body cut mid-document falls back to
    /// <see cref="ParseErrorBody"/>'s plain-text path exactly as a body that was never JSON does.</summary>
    internal static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[maxBytes];
        var read = 0;

        while (read < buffer.Length)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (got == 0)
            {
                break;
            }

            read += got;
        }

        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>Graph spells <c>Retry-After</c> either as a number of seconds or as an HTTP date; both mean
    /// "do not come back before then". A date already in the past, or a negative delta, means nothing to
    /// wait for. <paramref name="time"/> is what a date is measured against, so a fake clock in a test moves
    /// this the same as everything else the owning <see cref="OneDriveClient"/> does.</summary>
    private static TimeSpan? RetryAfterOf(HttpResponseMessage response, TimeProvider time)
    {
        var header = response.Headers.RetryAfter;
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : null;
        }

        if (header.Date is { } date)
        {
            var wait = date - time.GetUtcNow();
            return wait > TimeSpan.Zero ? wait : null;
        }

        return null;
    }

    private static bool CarriesCredential(string? message) =>
        message is not null && Array.Exists(CredentialMarkers, marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>The underlying exception is normally carried as the inner exception, but not when anything
    /// in its chain carries a credential: <see cref="Exception.ToString"/> prints the WHOLE chain, and
    /// <c>ToString</c> is what a logger writes — so keeping it would put the bearer token in the log that
    /// the scrubbed <see cref="StorageException.ProviderMessage"/> just kept out of the API.
    ///
    /// <para>The whole chain, not just the outer message: a transport wrapper's own message is bland
    /// ("An error occurred while sending the request") while the socket or TLS exception underneath it can
    /// quote the request line. Judging the wrapper alone would let exactly the case the <c>eyJ</c> marker
    /// exists for straight through.</para></summary>
    private static Exception? SafeInner(Exception? ex) =>
        ex is null || CarriesCredentialAnywhere(ex) ? null : ex;

    /// <summary>Whether any message in an exception's inner chain — <see cref="AggregateException"/>
    /// branches included — carries a credential marker.</summary>
    private static bool CarriesCredentialAnywhere(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (CarriesCredential(current.Message))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var nested in aggregate.InnerExceptions)
                {
                    if (CarriesCredentialAnywhere(nested))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static StorageException MapTokenRefusal(RefreshTokenRefusedException ex, string operation)
    {
        var code = ex.ErrorCode;
        var auth = new StorageAuthException(
            Provider,
            $"{operation} failed: the account's credentials were refused ({code ?? "token error"}).",
            ex.StatusCode == 0 ? null : ex.StatusCode,
            Scrub(ex.Message),
            SafeInner(ex));

        if (string.Equals(code, "invalid_grant", StringComparison.Ordinal))
        {
            auth.Data[PermanentAuthKey] = true;
        }

        return auth;
    }

    private static StorageException MapService(int status, string? code, string? rawMessage, string operation, TimeSpan? retryAfter)
    {
        var providerStatus = status == 0 ? null : (int?)status;
        var message = Scrub(rawMessage);
        var label = code is { Length: > 0 } ? code : $"HTTP {status.ToString(CultureInfo.InvariantCulture)}";

        var mapped = ByCode(code, status, label, providerStatus, message, operation)
            ?? ByStatus(status, label, providerStatus, message, operation);

        if (retryAfter is { } wait)
        {
            mapped.Data[RetryAfterKey] = wait;
        }

        if (code is { Length: > 0 })
        {
            mapped.Data[CodeKey] = code;
        }

        return mapped;
    }

    private static StorageException? ByCode(string? code, int status, string label, int? providerStatus, string? message, string operation)
    {
        if (code is not { Length: > 0 })
        {
            return null;
        }

        if (RateLimitCodes.Contains(code))
        {
            return new StorageRateLimitedException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (QuotaCodes.Contains(code))
        {
            return new StorageQuotaExceededException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (NotFoundCodes.Contains(code))
        {
            return new StorageNotFoundException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (ConflictCodes.Contains(code))
        {
            return new StorageConflictException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (AuthCodes.Contains(code))
        {
            return new StorageAuthException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        // A 5xx labelled `generalException` is an outage; the same word on a 4xx is Graph shrugging at a
        // request it did not like, which no retry would improve.
        return UnavailableCodes.Contains(code) && status >= 500
            ? new StorageUnavailableException(Provider, $"{operation} failed: {label}.", providerStatus, message, null)
            : null;
    }

    private static StorageException ByStatus(int status, string label, int? providerStatus, string? message, string operation) => status switch
    {
        401 or 403 => new StorageAuthException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        404 or 410 => new StorageNotFoundException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),

        // 423 Locked: the item exists and somebody else is holding it (a checked-out SharePoint file). That
        // is a conflict the caller may resolve, not an outage the adapter should climb a ladder against.
        409 or 412 or 423 => new StorageConflictException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        429 => new StorageRateLimitedException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        507 => new StorageQuotaExceededException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        500 or 502 or 503 or 504 => new StorageUnavailableException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        _ => new StorageException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
    };

    private static (string? Code, string? Message) ParseErrorBody(string? body)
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

            var code = error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

            var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : body;

            return (code, message);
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
