using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.Dropbox;

/// <summary>Maps Dropbox API and transport failures to <see cref="StorageException"/> subtypes (DS §5.4). The
/// single place every Dropbox call routes its failures through — a raw HTTP or JSON exception must never
/// escape the adapter.
///
/// <para><b>A 409 is an answer, not an outage.</b> Dropbox reports every endpoint-specific refusal as
/// <c>409</c> and says WHICH refusal in <c>error_summary</c>: a <c>/</c>-joined path of union tags
/// (<c>path/not_found/..</c>, <c>to/conflict/file/...</c>) with trailing dots Dropbox adds so nobody matches
/// the whole string. For a 409 the tags decide; for everything else the status does. The tags are parked on
/// the exception (<see cref="SummaryKey"/>, read through <see cref="HasSummary"/>) for the few callers that
/// must tell two 409s apart — a file conflict from a folder conflict — and never to choose an exception type
/// a second time.</para>
///
/// <para>A throttled answer carries <c>Retry-After</c>, and Dropbox repeats it in the body as
/// <c>error.retry_after</c>; either is enough, the header wins. It is parked in
/// <see cref="Exception.Data"/> under <see cref="RetryAfterKey"/> so <see cref="DropboxPipeline"/>'s delay
/// generator can read it back after the exception has travelled through Polly.</para>
///
/// <para><c>error_summary</c> is carried as the provider message — it is what Dropbox said — but only after
/// <see cref="Scrub"/>: Dropbox itself does not echo credentials, but a proxy or a mis-set header can, and a
/// bearer token in a log is a bearer token leaked.</para></summary>
internal static partial class DropboxErrors
{
    internal const string Provider = "dropbox";

    /// <summary>Marks a mapped <see cref="StorageAuthException"/> that no retry and no re-run can fix:
    /// <c>invalid_grant</c> from the token endpoint means the refresh token has been revoked or the app's
    /// access removed, and only a new consent cures it. Core reads it to say "re-authorise" rather than "try
    /// again later" (FS §4.3).</summary>
    internal const string PermanentAuthKey = "psps.dropbox.permanentAuthFailure";

    /// <summary>Where a mapped exception carries the <see cref="TimeSpan"/> Dropbox asked the caller to
    /// wait, read back by <see cref="DropboxPipeline"/>.</summary>
    internal const string RetryAfterKey = "psps.dropbox.retryAfter";

    /// <summary>Where a mapped exception carries the normalised <c>error_summary</c> tags
    /// (<c>to/conflict/file</c> — no trailing dots).</summary>
    internal const string SummaryKey = "psps.dropbox.errorSummary";

    /// <summary>Where a mapped exception carries the <c>correct_offset</c> an upload session's
    /// <c>incorrect_offset</c> refusal names — Dropbox's own word on how many bytes the session holds, which
    /// is what <see cref="DropboxUploadSession.RewindAsync"/> reconciles ADR-0017's crash window from. Read
    /// here, where the body is mapped, so a malformed one can never escape as a parse failure.</summary>
    internal const string CorrectOffsetKey = "psps.dropbox.correctOffset";

    private const string WithheldMessage = "(provider message withheld: it contained a credential)";

    /// <summary>Tags that mean the thing named is not there. <c>not_folder</c> is here too: a lookup that
    /// walked through a FILE where a folder was expected found nothing at the name asked about.</summary>
    private static readonly HashSet<string> NotFoundTags = new(StringComparer.Ordinal) { "not_found", "not_folder", "not_file" };

    private static readonly HashSet<string> ConflictTags = new(StringComparer.Ordinal) { "conflict" };

    private static readonly HashSet<string> QuotaTags = new(StringComparer.Ordinal) { "insufficient_space", "insufficient_quota" };

    /// <summary><c>too_many_write_operations</c> is Dropbox's namespace lock: another write to the same
    /// folder tree was in flight. It comes back as a 409 (inside a write error) or as a 429, and in both
    /// cases a later attempt succeeds, so it is rate-limiting rather than a refusal.</summary>
    private static readonly HashSet<string> RateLimitTags = new(StringComparer.Ordinal) { "too_many_write_operations", "too_many_requests" };

    private static readonly HashSet<string> AuthTags = new(StringComparer.Ordinal)
    {
        "expired_access_token", "invalid_access_token", "missing_scope", "user_suspended", "invalid_select_user",
        "invalid_select_admin", "route_access_denied", "invalid_account_type", "no_permission",
    };

    /// <summary>Fragments that mark a message as carrying a credential. Matching one drops the message WHOLE
    /// rather than editing it: a partial redaction is a guess.
    ///
    /// <para>Unlike OneDrive's list, a bare <c>access_token</c> is NOT a marker: Dropbox's own error tags are
    /// <c>expired_access_token</c> and <c>invalid_access_token</c>, and withholding them would hide the one
    /// word that says what went wrong. An access token VALUE is still caught — after <c>Bearer </c>, as a
    /// field (<see cref="AccessTokenField"/>), or bare by its <c>sl.</c> shape
    /// (<see cref="ShortLivedToken"/>).</para></summary>
    private static readonly string[] CredentialMarkers =
    [
        "Bearer ", "Authorization", "refresh_token", "client_secret", "code_verifier", "eyJ",
    ];

    /// <summary>Turns anything thrown under a Dropbox call into the <see cref="StorageException"/> the
    /// contract allows out of an adapter.</summary>
    public static StorageException Map(Exception ex, string operation)
    {
        ArgumentNullException.ThrowIfNull(ex);

        if (ex is StorageException storage)
        {
            return storage;
        }

        // A token refusal can surface wrapped: RefreshTokenSource runs underneath whatever call needed a
        // token. Unwrap it first, or a revoked grant would map to a generic failure and lose its marker.
        if (Find<RefreshTokenRefusedException>(ex) is { } refusal)
        {
            return MapTokenRefusal(refusal, operation);
        }

        return ex switch
        {
            BrokenCircuitException => new StorageUnavailableException(Provider, $"{operation} failed: the provider circuit is open.", inner: ex),

            // Local backpressure, not a provider failure: this process already has more Dropbox work queued
            // than the adapter agreed to hold (DS §5.3). The operation is left out of the message: nothing
            // about the request was wrong.
            RateLimiterRejectedException => new StorageRateLimitedException(Provider, "Dropbox request queue is full", inner: ex),

            // A body that is not Dropbox's JSON. The request happened and the answer was unusable — a plain
            // failure, not an outage.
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

    /// <summary>The mapping for a raw HTTP response. The body is Dropbox's usual
    /// <c>{"error_summary":"…","error":{…}}</c> for 401/403/409/429; a 400 or a proxy's page is plain text
    /// and becomes the provider message verbatim.</summary>
    public static StorageException MapResponse(HttpStatusCode status, string? body, string operation, TimeSpan? retryAfter = null)
    {
        var parsed = ParseErrorBody(body);
        var tags = Tags(parsed.Summary);
        var message = Scrub(parsed.Summary ?? parsed.Text);
        var providerStatus = (int)status == 0 ? null : (int?)status;
        var label = tags.Length > 0 ? string.Join('/', tags) : $"HTTP {((int)status).ToString(CultureInfo.InvariantCulture)}";

        var mapped = ByTags(tags, (int)status, label, providerStatus, message, operation)
            ?? ByStatus((int)status, label, providerStatus, message, operation);

        if ((retryAfter ?? parsed.RetryAfter) is { } wait)
        {
            mapped.Data[RetryAfterKey] = wait;
        }

        if (parsed.CorrectOffset is { } correct)
        {
            mapped.Data[CorrectOffsetKey] = correct;
        }

        if (tags.Length > 0)
        {
            mapped.Data[SummaryKey] = string.Join('/', tags);
        }

        return mapped;
    }

    /// <summary>Turns a failed raw response into the adapter's exception. The wall clock and the default
    /// error-body cap — good enough for a test that maps a response by hand, never for a live call, which
    /// goes through the <see cref="TimeProvider"/>/cap overload below with the owning
    /// <see cref="DropboxClient"/>'s own values.</summary>
    public static Task<StorageException> FromResponseAsync(HttpResponseMessage response, string operation, CancellationToken ct) =>
        FromResponseAsync(response, operation, TimeProvider.System, DropboxResilienceOptions.DefaultMaxErrorBodyBytes, ct);

    /// <summary>Turns a failed raw response into the adapter's exception, reading the body and the
    /// <c>Retry-After</c> header first. Does NOT dispose the response — the caller owns it.
    ///
    /// <para><paramref name="timeProvider"/> is what an HTTP-date <c>Retry-After</c> is measured against —
    /// pass the same clock the owning <see cref="DropboxClient"/> uses, or a fake clock in a test would move
    /// only part of the call. <paramref name="maxErrorBodyBytes"/> caps how much of the body is read: an
    /// error body is never the caller's own content, but a misbehaving proxy or gateway can still answer with
    /// megabytes of HTML, and mapping a failure must not buffer all of it (DS §7.5). Both are required and
    /// come before <paramref name="ct"/>, which stays last (DS conventions) — an overload, not a trailing
    /// default, is what lets a caller that only has a response and an operation name skip them.</para></summary>
    public static async Task<StorageException> FromResponseAsync(
        HttpResponseMessage response,
        string operation,
        TimeProvider timeProvider,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(timeProvider);

        string? body = null;
        try
        {
            body = await ReadBoundedStringAsync(response.Content, maxErrorBodyBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // A body we cannot read tells us nothing; the status still does.
        }

        return MapResponse(response.StatusCode, body, operation, RetryAfterOf(response, timeProvider));
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of a response's content as UTF-8 text (DS §7.5) —
    /// the identical helper OneDrive's errors class carries, kept as its own copy rather than shared across
    /// assemblies.</summary>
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

    /// <summary>Whether the pipeline may retry a failure. Only ever applied to requests without a body: the
    /// caller's content stream is forward-only (DS §5.3).
    ///
    /// <para>An open circuit is not a retry candidate — retrying it just burns attempts. Neither is any auth
    /// failure (they all map to <see cref="StorageAuthException"/>, which is not in the set below), nor any
    /// endpoint answer except Dropbox's namespace-lock <c>too_many_write_operations</c>.</para></summary>
    public static bool IsRetryable(Exception ex)
    {
        if (ex is BrokenCircuitException)
        {
            return false;
        }

        return Map(ex, "probe") is StorageRateLimitedException or StorageUnavailableException;
    }

    /// <summary>The wait Dropbox asked for, or null when the exception carries none.</summary>
    public static TimeSpan? RetryAfter(Exception? ex) => ex?.Data[RetryAfterKey] as TimeSpan?;

    /// <summary>The normalised <c>error_summary</c> tags (<c>to/conflict/file</c>), or null for a failure
    /// that carried none.</summary>
    public static string? SummaryOf(Exception? ex) => ex?.Data[SummaryKey] as string;

    /// <summary>The <c>correct_offset</c> an <c>incorrect_offset</c> refusal named, or null.</summary>
    public static long? CorrectOffsetOf(Exception? ex) => ex?.Data[CorrectOffsetKey] as long?;

    /// <summary>Whether a failure says the upload SESSION is gone — <c>not_found</c> (never existed, or
    /// expired after Dropbox's 48 hours) or <c>closed</c> (already finished) — directly or wrapped as
    /// <c>lookup_failed/…</c> the way <c>upload_session/finish</c> reports it. Nobody can resume such a
    /// session, so it becomes <see cref="StorageSessionLostException"/> (DS §6.2).</summary>
    public static bool IsSessionGone(Exception? ex) =>
        SummaryOf(ex) is { } summary
        && (summary is "not_found" or "closed"
            || summary.StartsWith("not_found/", StringComparison.Ordinal)
            || summary.StartsWith("closed/", StringComparison.Ordinal)
            || summary.StartsWith("lookup_failed/not_found", StringComparison.Ordinal)
            || summary.StartsWith("lookup_failed/closed", StringComparison.Ordinal));

    /// <summary>A failure against an upload SESSION, re-classified: a session that is gone is
    /// <see cref="StorageSessionLostException"/>; everything else is unchanged (an <c>incorrect_offset</c>
    /// stays a plain <see cref="StorageException"/> carrying <see cref="CorrectOffsetKey"/>).</summary>
    public static StorageException ForSession(StorageException mapped, string operation)
    {
        ArgumentNullException.ThrowIfNull(mapped);

        if (!IsSessionGone(mapped))
        {
            return mapped;
        }

        var lost = new StorageSessionLostException(
            Provider,
            $"{operation} failed: the provider no longer knows this upload session.",
            mapped.ProviderStatus,
            mapped.ProviderMessage);

        foreach (var key in new[] { SummaryKey, CorrectOffsetKey })
        {
            if (mapped.Data.Contains(key))
            {
                lost.Data[key] = mapped.Data[key];
            }
        }

        return lost;
    }

    /// <summary>Whether the failure's <c>error_summary</c> begins with the whole tags of
    /// <paramref name="prefix"/> — <c>to/conflict</c> matches <c>to/conflict/file</c>, <c>to/conf</c> does
    /// not.</summary>
    public static bool HasSummary(Exception? ex, string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        return SummaryOf(ex) is { } summary
            && (string.Equals(summary, prefix, StringComparison.Ordinal)
                || summary.StartsWith(prefix + "/", StringComparison.Ordinal));
    }

    /// <summary>Drops a provider message that carries a credential.</summary>
    internal static string? Scrub(string? message) =>
        CarriesCredential(message) ? WithheldMessage : message;

    /// <summary>Dropbox's short-lived access tokens are <c>sl.</c> followed by a long base64url run — which may
    /// itself be dotted (<c>sl.u.AAAA…</c>, <c>sl.t.AAAA…</c>) — and they can appear bare, with no
    /// <c>Bearer</c> in front, in a proxy's echo of a request.</summary>
    [GeneratedRegex(@"\bsl\.[A-Za-z0-9._-]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex ShortLivedToken();

    /// <summary><c>access_token</c> as a FIELD — <c>access_token=…</c>, <c>"access_token":"…"</c>,
    /// <c>access_token: …</c> — which is how a token endpoint's echoed response or a logged query string
    /// carries one.</summary>
    [GeneratedRegex(@"access_token\s*[""':=]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AccessTokenField();

    private static bool CarriesCredential(string? message) =>
        message is not null
        && (Array.Exists(CredentialMarkers, marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase))
            || AccessTokenField().IsMatch(message)
            || ShortLivedToken().IsMatch(message));

    /// <summary>The underlying exception is kept as the inner one only when nothing in its chain carries a
    /// credential: <see cref="Exception.ToString"/> prints the WHOLE chain, and that is what a logger writes.
    /// The whole chain, because a transport wrapper's own message is bland while the socket or proxy
    /// exception underneath can quote the request.</summary>
    private static Exception? SafeInner(Exception? ex) =>
        ex is null || CarriesCredentialAnywhere(ex) ? null : ex;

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

    private static StorageException? ByTags(string[] tags, int status, string label, int? providerStatus, string? message, string operation)
    {
        if (tags.Length == 0)
        {
            return null;
        }

        // Order matters only where a summary could carry two families at once; none of Dropbox's documented
        // ones do, and the auth check comes first so a credential problem is never read as anything milder.
        if (status is 401 or 403 || tags.Any(AuthTags.Contains))
        {
            return new StorageAuthException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (tags.Any(RateLimitTags.Contains))
        {
            return new StorageRateLimitedException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (tags.Any(QuotaTags.Contains))
        {
            return new StorageQuotaExceededException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (tags.Any(NotFoundTags.Contains))
        {
            return new StorageNotFoundException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        if (tags.Any(ConflictTags.Contains))
        {
            return new StorageConflictException(Provider, $"{operation} failed: {label}.", providerStatus, message, null);
        }

        // An endpoint error nobody listed above (`disallowed_name`, `malformed_path`, `restricted_content`, a
        // tag Dropbox adds tomorrow) is Dropbox refusing THIS request: a plain failure, never retried. Only a
        // 409 is decided here; any other status falls through to its own mapping.
        return status == 409
            ? new StorageException(Provider, $"{operation} failed: {label}.", providerStatus, message, null)
            : null;
    }

    private static StorageException ByStatus(int status, string label, int? providerStatus, string? message, string operation) => status switch
    {
        401 or 403 => new StorageAuthException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        429 => new StorageRateLimitedException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        507 => new StorageQuotaExceededException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        500 or 502 or 503 or 504 => new StorageUnavailableException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
        _ => new StorageException(Provider, $"{operation} failed: {label}.", providerStatus, message, null),
    };

    /// <summary>The summary's union tags, without Dropbox's trailing dots or empty segments:
    /// <c>path/not_found/..</c> → <c>[path, not_found]</c>.
    ///
    /// <para>A summary that is not made of Dropbox-shaped tags (lower-case words and underscores) yields NO
    /// tags at all. The tags go into the exception's own message, so a body that only pretends to be
    /// Dropbox's — a proxy echoing a header, say — must not be able to put arbitrary text there; its words
    /// still reach <see cref="StorageException.ProviderMessage"/>, through <see cref="Scrub"/>.</para></summary>
    private static string[] Tags(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || CarriesCredential(summary))
        {
            return [];
        }

        var tags = summary
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(tag => tag.Trim('.').Length > 0)
            .ToArray();

        return tags.Length > 0 && tags.All(tag => TagShape().IsMatch(tag)) ? tags : [];
    }

    [GeneratedRegex("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TagShape();

    private readonly record struct ErrorBody(string? Summary, string? Text, TimeSpan? RetryAfter, long? CorrectOffset = null);

    /// <summary><c>correct_offset</c> anywhere in the structured error, a few levels down: append_v2 says
    /// <c>{".tag":"incorrect_offset","correct_offset":N}</c>, finish wraps the same thing in
    /// <c>lookup_failed</c>.</summary>
    private static long? FindCorrectOffset(JsonElement element, int depth)
    {
        if (element.ValueKind != JsonValueKind.Object || depth > 3)
        {
            return null;
        }

        if (element.TryGetProperty("correct_offset", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var offset) && offset >= 0)
        {
            return offset;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (FindCorrectOffset(property.Value, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static ErrorBody ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new ErrorBody(null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ErrorBody(null, body, null);
            }

            var summary = root.TryGetProperty("error_summary", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : null;

            TimeSpan? retryAfter = null;
            long? correctOffset = root.TryGetProperty("error", out var structured) ? FindCorrectOffset(structured, 0) : null;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("retry_after", out var wait) && wait.ValueKind == JsonValueKind.Number
                && wait.TryGetInt64(out var seconds) && seconds > 0 && seconds < int.MaxValue)
            {
                retryAfter = TimeSpan.FromSeconds(seconds);
            }

            return new ErrorBody(summary, summary is null ? body : null, retryAfter, correctOffset);
        }
        catch (JsonException)
        {
            return new ErrorBody(null, body, null);
        }
    }

    /// <summary>Dropbox spells <c>Retry-After</c> as a number of seconds; an HTTP date is read too, in case
    /// something in front of Dropbox rewrites it. A wait in the past means nothing to wait for.
    /// <paramref name="time"/> is what a date is measured against, so a fake clock in a test moves this the
    /// same as everything else the owning <see cref="DropboxClient"/> does.</summary>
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
