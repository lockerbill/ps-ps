namespace Psps.Adapters.GoogleDrive;

/// <summary>Shape of the adapter's Polly pipeline (DS §5.3): at most <paramref name="MaxAttempts"/>
/// attempts of a retryable non-body call with exponential jittered backoff from
/// <paramref name="BaseDelay"/> to <paramref name="MaxDelay"/>, at most
/// <paramref name="ConcurrencyLimit"/> requests in flight per partition with
/// <paramref name="QueueLimit"/> allowed to wait for a permit, and a circuit that opens for
/// <paramref name="BreakDuration"/> after <paramref name="BreakerFailures"/> consecutive failures.</summary>
internal sealed record GoogleDriveResilienceOptions(
    int ConcurrencyLimit,
    int QueueLimit,
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    int BreakerFailures,
    TimeSpan BreakDuration)
{
    /// <summary>Drive gets four concurrent requests per partition, not S3's sixteen (DS §5.3): the quota
    /// that matters is the per-user one shared across every partition on the same OAuth client, and the
    /// token bucket of <see cref="GoogleDriveRateLimiterOptions"/> is what actually rations it.</summary>
    public static readonly GoogleDriveResilienceOptions Default = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 6,
        BaseDelay: TimeSpan.FromMilliseconds(500),
        MaxDelay: TimeSpan.FromSeconds(60),
        BreakerFailures: 5,
        BreakDuration: TimeSpan.FromSeconds(60));
}
