namespace Psps.Core.Errors;

/// <summary>Too many attempts, come back later (FS §15 <c>RateLimited</c>): the share endpoint's IP and
/// token limits, and the per-token password lockout (DS §9.4). The HTTP layer answers 429 and turns
/// <see cref="RetryAfter"/> into the <c>Retry-After</c> header.</summary>
public sealed class RateLimitedException(string message, TimeSpan retryAfter) : PspsException("RateLimited", message)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
