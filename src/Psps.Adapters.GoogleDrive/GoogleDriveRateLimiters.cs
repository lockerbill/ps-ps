using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Token-bucket shape of one OAuth client's share of Drive's per-user quota (DS §7.3 ruling):
/// <paramref name="Burst"/> permits in the bucket, refilled with <paramref name="TokensPerPeriod"/> every
/// <paramref name="ReplenishmentPeriod"/>, and <paramref name="QueueLimit"/> callers allowed to wait.
///
/// <para>50 permits a second with a burst of 100 is ≈ 3 000 requests a minute per client id, comfortably
/// under Google's ~12 000/min/user even when several ps-ps instances share the same OAuth client. The queue
/// is deliberately much deeper than the per-partition one (256 vs 64): this limiter is shared by every
/// partition on the client, so a burst from one partition has to wait rather than fail the others.</para></summary>
internal sealed record GoogleDriveRateLimiterOptions(int Burst, int TokensPerPeriod, TimeSpan ReplenishmentPeriod, int QueueLimit)
{
    public static readonly GoogleDriveRateLimiterOptions Default = new(100, 50, TimeSpan.FromSeconds(1), 256);
}

/// <summary>One OAuth client id's token bucket. Shared by every partition configured with that client id,
/// which is the point: Drive's quota is per user, not per partition (DS §7.3).</summary>
internal sealed class GoogleDriveRateLimiter : IDisposable
{
    public GoogleDriveRateLimiter(GoogleDriveRateLimiterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = options.Burst,
            TokensPerPeriod = options.TokensPerPeriod,
            ReplenishmentPeriod = options.ReplenishmentPeriod,
            QueueLimit = options.QueueLimit,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true,
        });
    }

    public RateLimiter Limiter { get; }

    public void Dispose() => Limiter.Dispose();
}

/// <summary>The process-wide registry of per-client-id Drive rate limiters (DS §7.3). Registered as a
/// singleton in <c>PspsServer</c> and handed to <see cref="GoogleDriveAdapterFactory"/>, so two partitions
/// configured with the same OAuth client get the SAME bucket — the quota they are sharing is Google's
/// per-user one, and a limiter per partition would let n partitions spend n times the allowance.
///
/// <para>Keyed by client id alone. Two accounts using one OAuth client do have separate per-user quotas, but
/// they also share the client's own project-level quota, and erring towards one bucket costs a little
/// throughput where splitting would cost a 403 storm.</para></summary>
public sealed class GoogleDriveRateLimiters : IDisposable
{
    private readonly ConcurrentDictionary<string, GoogleDriveRateLimiter> _limiters = new(StringComparer.Ordinal);
    private readonly GoogleDriveRateLimiterOptions _options;
    private bool _disposed;

    public GoogleDriveRateLimiters()
        : this(GoogleDriveRateLimiterOptions.Default)
    {
    }

    internal GoogleDriveRateLimiters(GoogleDriveRateLimiterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    internal GoogleDriveRateLimiter Get(string clientId)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _limiters.GetOrAdd(clientId, _ => new GoogleDriveRateLimiter(_options));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var limiter in _limiters.Values)
        {
            limiter.Dispose();
        }

        _limiters.Clear();
    }
}
