namespace Psps.Adapters.Dropbox;

/// <summary>Shape of the adapter's Polly pipeline (DS §5.3, §7.5): at most <paramref name="MaxAttempts"/>
/// attempts of a retryable non-body call with exponential jittered backoff from
/// <paramref name="BaseDelay"/> to <paramref name="MaxDelay"/> — unless Dropbox named a <c>Retry-After</c>,
/// which wins — at most <paramref name="ConcurrencyLimit"/> requests in flight per partition with
/// <paramref name="QueueLimit"/> allowed to wait for a permit, and a circuit that opens for
/// <paramref name="BreakDuration"/> after <paramref name="BreakerFailures"/> consecutive failures, and each
/// attempt bounded by <paramref name="AttemptTimeout"/> (see <see cref="DefaultAttemptTimeout"/>).</summary>
internal sealed record DropboxResilienceOptions(
    int ConcurrencyLimit,
    int QueueLimit,
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    int BreakerFailures,
    TimeSpan BreakDuration,
    TimeSpan? AttemptTimeout = null,
    TimeSpan? CompleteAttemptTimeout = null,
    TimeSpan? ResponseWaitTimeout = null,
    int? MaxErrorBodyBytes = null)
{
    /// <summary>What bounds the wait for a RESPONSE once a caller's request body — a <c>files/upload</c>, an
    /// <c>upload_session/append_v2</c> — has gone out completely, when <see cref="ResponseWaitTimeout"/> is
    /// not set. The send up to that point is bounded only by the caller's own token; once every byte of the
    /// body is on the wire there has to be some ceiling on how long Dropbox gets to answer (DS §7.5).</summary>
    public static readonly TimeSpan DefaultResponseWaitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The response-wait timeout actually applied.</summary>
    public TimeSpan EffectiveResponseWaitTimeout => ResponseWaitTimeout ?? DefaultResponseWaitTimeout;

    /// <summary>How much of a failed response's body <see cref="DropboxErrors"/> reads before mapping it,
    /// when <see cref="MaxErrorBodyBytes"/> is not set (DS §7.5).</summary>
    public const int DefaultMaxErrorBodyBytes = 64 * 1024;

    /// <summary>The error-body cap actually applied.</summary>
    public int EffectiveMaxErrorBodyBytes => MaxErrorBodyBytes ?? DefaultMaxErrorBodyBytes;


    /// <summary>What bounds ONE attempt at the request that COMPLETES an upload session when
    /// <see cref="CompleteAttemptTimeout"/> is not set. Longer than <see cref="DefaultAttemptTimeout"/> on
    /// purpose: the provider assembles the whole object before it answers, which for a multi-gigabyte
    /// session can take minutes, and a completion cut off at 100 s is retried into a session the provider has
    /// already closed.</summary>
    public static readonly TimeSpan DefaultCompleteAttemptTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The completion attempt timeout actually applied.</summary>
    public TimeSpan EffectiveCompleteAttemptTimeout => CompleteAttemptTimeout ?? DefaultCompleteAttemptTimeout;

    /// <summary>What bounds ONE attempt when <see cref="AttemptTimeout"/> is not set: the token fetch, and —
    /// for a request that carries no caller body — the send up to the response headers. The same 100 s
    /// <c>HttpClient.Timeout</c> used to give, but without covering an upload's body or a download's
    /// stream, which may take as long as the line needs.</summary>
    public static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(100);

    /// <summary>The attempt timeout actually applied.</summary>
    public TimeSpan EffectiveAttemptTimeout => AttemptTimeout ?? DefaultAttemptTimeout;


    /// <summary>The same numbers Drive and OneDrive use (DS §5.3). There is no shared bucket as there is for
    /// Drive: Dropbox rate-limits per app and per user and SAYS so in the response (<c>Retry-After</c>, and
    /// <c>error.retry_after</c> in the body), so what rations a throttled account is Dropbox's own number,
    /// not a bucket the adapter guessed at.</summary>
    public static readonly DropboxResilienceOptions Default = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 6,
        BaseDelay: TimeSpan.FromMilliseconds(500),
        MaxDelay: TimeSpan.FromSeconds(60),
        BreakerFailures: 5,
        BreakDuration: TimeSpan.FromSeconds(60),
        AttemptTimeout: DefaultAttemptTimeout,
        CompleteAttemptTimeout: DefaultCompleteAttemptTimeout);
}
