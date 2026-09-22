namespace Psps.Adapters.Dropbox;

/// <summary>Shape of the adapter's Polly pipeline (DS §5.3, §7.5): at most <paramref name="MaxAttempts"/>
/// attempts of a retryable non-body call with exponential jittered backoff from
/// <paramref name="BaseDelay"/> to <paramref name="MaxDelay"/> — unless Dropbox named a <c>Retry-After</c>,
/// which wins — at most <paramref name="ConcurrencyLimit"/> requests in flight per partition with
/// <paramref name="QueueLimit"/> allowed to wait for a permit, and a circuit that opens for
/// <paramref name="BreakDuration"/> after <paramref name="BreakerFailures"/> consecutive failures.</summary>
internal sealed record DropboxResilienceOptions(
    int ConcurrencyLimit,
    int QueueLimit,
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    int BreakerFailures,
    TimeSpan BreakDuration)
{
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
        BreakDuration: TimeSpan.FromSeconds(60));
}
