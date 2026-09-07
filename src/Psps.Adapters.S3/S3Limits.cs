namespace Psps.Adapters.S3;

/// <summary>The S3 protocol limits the adapter has to plan around (DS §7.2), as a record so tests can
/// shrink them: <paramref name="SingleRequestMax"/> is the largest <c>PutObject</c> body (5 GiB — above
/// it <see cref="S3Adapter.PutAsync"/> switches to an internal multipart upload),
/// <paramref name="InternalPartSize"/> the part size that internal multipart uses,
/// <paramref name="CopyPartSize"/> the range size of an <c>UploadPartCopy</c>, and
/// <paramref name="MinPartSize"/> the 5 MiB floor S3 puts on every part except the last.</summary>
internal sealed record S3Limits(long SingleRequestMax, long InternalPartSize, long CopyPartSize, long MinPartSize)
{
    public static readonly S3Limits Default = new(5L << 30, 64L << 20, 1L << 30, 5L << 20);
}

/// <summary>Shape of the adapter's Polly pipeline (DS §5.3): at most <paramref name="MaxAttempts"/>
/// attempts of a retryable non-body call with exponential jittered backoff from
/// <paramref name="BaseDelay"/> to <paramref name="MaxDelay"/>, at most
/// <paramref name="ConcurrencyLimit"/> requests in flight, and a circuit that opens for
/// <paramref name="BreakDuration"/> after <paramref name="BreakerFailures"/> consecutive failures.</summary>
internal sealed record S3ResilienceOptions(
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    int ConcurrencyLimit,
    int BreakerFailures,
    TimeSpan BreakDuration)
{
    public static readonly S3ResilienceOptions Default =
        new(6, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(60), 16, 5, TimeSpan.FromSeconds(60));

    /// <summary>How many requests may WAIT for a permit before the limiter starts rejecting them. Finite on
    /// purpose: an unbounded queue answers overload by growing until the process runs out of memory, and
    /// every request in it is a caller already waiting. Overflow is reported as
    /// <c>StorageRateLimitedException</c> — the same "back off and come back" S3 itself answers with.</summary>
    public int QueueLimit { get; init; } = 64;
}
