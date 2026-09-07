using System.Threading.RateLimiting;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.S3;

/// <summary>The per-adapter Polly pipeline every S3 request goes through (DS §5.3): a concurrency limiter
/// on the outside, then a circuit breaker, then — only for requests that carry no body — a retry with
/// exponential jittered backoff.
///
/// <para>A request with a body (<c>PutObject</c>, <c>UploadPart</c>) is never retried: the caller's content
/// stream is forward-only, so a second attempt would send a truncated body. Those failures surface to the
/// caller, which re-sends the part (FS §6.2). The SDK's own retries are off (<c>MaxErrorRetry = 0</c>) for
/// the same reason.</para>
///
/// <para>Every exception leaving <see cref="ExecuteAsync"/> is a <see cref="StorageException"/>: SDK types
/// are mapped by <see cref="S3Errors"/>, and only the caller's own cancellation passes through as
/// <see cref="OperationCanceledException"/>.</para></summary>
internal sealed class S3Pipeline
{
    private readonly ResiliencePipeline _limitAndBreak;
    private readonly ResiliencePipeline _retry;

    public S3Pipeline(S3ResilienceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _limitAndBreak = new ResiliencePipelineBuilder()
            .AddConcurrencyLimiter(new ConcurrencyLimiterOptions
            {
                PermitLimit = options.ConcurrencyLimit,
                QueueLimit = int.MaxValue,
            })
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = args => ValueTask.FromResult(IsProviderFailure(args.Outcome.Exception, args.Context.CancellationToken)),
                FailureRatio = 1.0,
                MinimumThroughput = Math.Max(2, options.BreakerFailures),
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = options.BreakDuration,
            })
            .Build();

        // Polly rejects a retry strategy with zero attempts, so "one attempt" — a legitimate configuration,
        // and the one a test uses to isolate the breaker — is expressed as no retry strategy at all.
        _retry = options.MaxAttempts <= 1
            ? ResiliencePipeline.Empty
            : new ResiliencePipelineBuilder()
                .AddRetry(new RetryStrategyOptions
                {
                    ShouldHandle = args => ValueTask.FromResult(IsProviderFailure(args.Outcome.Exception, args.Context.CancellationToken)),
                    MaxRetryAttempts = options.MaxAttempts - 1,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = options.BaseDelay,
                    MaxDelay = options.MaxDelay,
                })
                .Build();
    }

    /// <summary>What the retry and the breaker both count as a provider failure. The caller's own
    /// cancellation is not one: a client hanging up says nothing about the provider, and counting it would
    /// let a handful of cancelled requests open the circuit on a healthy bucket for the whole break
    /// duration. A cancellation the caller did not ask for is the SDK's request timeout and still counts
    /// (DS §5.4). The caller's token comes from the resilience context, which carries the token passed to
    /// <see cref="ExecuteAsync"/>.</summary>
    private static bool IsProviderFailure(Exception? ex, CancellationToken callerToken) =>
        ex is not null
        && !(ex is OperationCanceledException && callerToken.IsCancellationRequested)
        && S3Errors.IsRetryable(ex);

    public async ValueTask<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, bool retry, string operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            return await _limitAndBreak.ExecuteAsync(
                async outerToken => retry
                    ? await _retry.ExecuteAsync(async token => await action(token).ConfigureAwait(false), outerToken).ConfigureAwait(false)
                    : await action(outerToken).ConfigureAwait(false),
                ct).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw S3Errors.Map(ex, operation);
        }
    }
}
