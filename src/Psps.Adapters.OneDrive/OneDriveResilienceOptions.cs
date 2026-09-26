namespace Psps.Adapters.OneDrive;

/// <summary>Shape of the adapter's Polly pipeline (DS §5.3, §7.4): at most <paramref name="MaxAttempts"/>
/// attempts of a retryable non-body call with exponential jittered backoff from
/// <paramref name="BaseDelay"/> to <paramref name="MaxDelay"/> — unless Graph named a
/// <c>Retry-After</c>, which wins — at most <paramref name="ConcurrencyLimit"/> requests in flight per
/// partition with <paramref name="QueueLimit"/> allowed to wait for a permit, and a circuit that opens for
/// <paramref name="BreakDuration"/> after <paramref name="BreakerFailures"/> consecutive failures, and each
/// attempt bounded by <paramref name="AttemptTimeout"/> (see <see cref="DefaultAttemptTimeout"/>).</summary>
internal sealed record OneDriveResilienceOptions(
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
    /// <summary>What bounds the wait for a RESPONSE once a caller's request body — a simple put, an upload
    /// fragment — has gone out completely, when <see cref="ResponseWaitTimeout"/> is not set. The send up to
    /// that point is bounded only by the caller's own token: a body may take as long as the line needs, but
    /// once every byte of it is on the wire there has to be some ceiling on how long Graph gets to answer
    /// (DS §7.4).</summary>
    public static readonly TimeSpan DefaultResponseWaitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The response-wait timeout actually applied.</summary>
    public TimeSpan EffectiveResponseWaitTimeout => ResponseWaitTimeout ?? DefaultResponseWaitTimeout;

    /// <summary>How much of a failed response's body <see cref="OneDriveErrors"/> reads before mapping it,
    /// when <see cref="MaxErrorBodyBytes"/> is not set. An error body is never the caller's own content, but a
    /// misbehaving proxy or gateway can still answer with megabytes of HTML, and mapping a failure must not
    /// buffer all of it (DS §7.4).</summary>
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


    /// <summary>The same numbers Drive uses (DS §5.3), and for the same reason: four concurrent requests per
    /// partition is well inside what Graph tolerates, and what actually rations a throttled account is
    /// Graph's own <c>Retry-After</c> rather than a bucket the adapter guessed at. There is no shared
    /// limiter as there is for Drive — Graph throttles per app AND per drive, and it says so in the response
    /// rather than leaving the client to model it.</summary>
    public static readonly OneDriveResilienceOptions Default = new(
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
