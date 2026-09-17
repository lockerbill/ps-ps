using System.Threading.RateLimiting;
using Polly;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Retry;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.S3;

/// <summary>The per-adapter Polly pipeline every S3 request goes through (DS §5.3). For a request that
/// carries no body the retry is the OUTER pipeline and the concurrency limiter + circuit breaker the inner
/// one: <c>retry( limit( break( call ) ) )</c>. A request with a body skips the retry and enters the inner
/// pipeline directly.
///
/// <para>That order is the point. A call waiting out its backoff is not talking to the provider, so it must
/// not be holding one of the partition's permits either — with the retry inside, a single throttled request
/// would keep a permit for its whole retry ladder and stall every other request on the partition, including
/// the long-lived <c>GetObject</c> streams the S3 surface serves. Each attempt takes a permit, gives it back
/// when it fails, and queues again for the next one.</para>
///
/// <para>The limiter's queue is finite (<see cref="S3ResilienceOptions.QueueLimit"/>). Overflow is local
/// backpressure rather than a provider failure: it surfaces as
/// <see cref="StorageRateLimitedException"/> ("S3 request queue is full"), which callers may come back from,
/// but the adapter never retries it itself — retrying a full queue only makes it fuller.</para>
///
/// <para>A request with a body (<c>PutObject</c>, <c>UploadPart</c>) is never retried: the caller's content
/// stream is forward-only, so a second attempt would send a truncated body. Those failures surface to the
/// caller, which re-sends the part (FS §6.2). The SDK's own retries are off (<c>MaxErrorRetry = 0</c>) for
/// the same reason.</para>
///
/// <para>Every exception leaving <see cref="ExecuteAsync"/> is a <see cref="StorageException"/>: SDK types
/// are mapped by <see cref="S3Errors"/>, and only the caller's own cancellation passes through as
/// <see cref="OperationCanceledException"/>.</para></summary>
internal sealed class S3Pipeline : IDisposable
{
    private readonly ConcurrencyLimiter _limiter;
    private readonly ResiliencePipeline _limitAndBreak;
    private readonly ResiliencePipeline _retry;
    private bool _disposed;

    public S3Pipeline(S3ResilienceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Constructed here rather than through `AddConcurrencyLimiter(options)` so the pipeline OWNS it and
        // can give it back: a limiter holds a timer and the queue of callers waiting on it, and one leaked
        // per partition that was ever configured is a leak that grows with the deployment.
        _limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = options.ConcurrencyLimit,
            QueueLimit = options.QueueLimit,
        });

        _limitAndBreak = new ResiliencePipelineBuilder()
            .AddRateLimiter(_limiter)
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
    /// <see cref="ExecuteAsync"/>.
    ///
    /// <para>A limiter rejection is not one either, even though the exception it maps to is retryable for
    /// the CALLER: it says this process already has more S3 work queued than it agreed to hold, and the
    /// provider was never asked. Retrying it inside the adapter would spend the attempts on a queue that is
    /// still full.</para></summary>
    private static bool IsProviderFailure(Exception? ex, CancellationToken callerToken) =>
        ex is not null
        && !(ex is OperationCanceledException && callerToken.IsCancellationRequested)
        && ex is not RateLimiterRejectedException
        && S3Errors.IsRetryable(ex);

    /// <summary>True once <see cref="Dispose"/> has run. The adapter that owns this pipeline is finished with
    /// it at that point, and every call through it is refused.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>Gives the concurrency limiter back. Idempotent, and the pipeline refuses work afterwards:
    /// calling through a disposed limiter would fail somewhere inside Polly with an exception the error
    /// mapper has no sensible answer for, so the refusal is stated here instead.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _limiter.Dispose();
    }

    public async ValueTask<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, bool retry, string operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            return retry
                ? await _retry.ExecuteAsync(
                    async outerToken => await _limitAndBreak.ExecuteAsync(
                        async token => await action(token).ConfigureAwait(false), outerToken).ConfigureAwait(false),
                    ct).ConfigureAwait(false)
                : await _limitAndBreak.ExecuteAsync(
                    async token => await action(token).ConfigureAwait(false), ct).ConfigureAwait(false);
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
