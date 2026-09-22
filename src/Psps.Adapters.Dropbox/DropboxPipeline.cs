using System.Threading.RateLimiting;
using Polly;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Retry;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Dropbox;

/// <summary>The Polly pipeline every Dropbox request goes through (DS §5.3, §7.5) — the same shape as OneDrive's. For a request that carries
/// no body the retry is the OUTER pipeline and everything else the inner one:
/// <c>retry( concurrency( break( call ) ) )</c>. A request with a body skips the retry and enters the inner
/// pipeline directly.
///
/// <para>That order is the point. A call waiting out its backoff is not talking to Dropbox, so it must not be
/// holding one of the partition's permits either — with the retry inside, a single throttled request would
/// keep its permit for its whole retry ladder and stall every other request on the partition, including the
/// long-lived downloads the S3 surface serves. Each attempt takes a permit, gives it back when it fails, and
/// queues again for the next one.</para>
///
/// <para><b>Dropbox's own <c>Retry-After</c> wins.</b> A throttled Dropbox response says exactly how long to
/// wait (in the header and again as <c>error.retry_after</c>), and that number is better than anything the adapter could invent: the
/// <see cref="RetryStrategyOptions.DelayGenerator"/> below prefers the value
/// <see cref="DropboxErrors"/> parked on the mapped exception and falls back to the jittered ladder when
/// there is none. It is capped at <see cref="DropboxResilienceOptions.MaxDelay"/>, because a provider — or
/// a proxy in front of one — asking for an hour must not hold one operation for an hour.</para>
///
/// <para>The concurrency limiter's queue is finite. Overflow is local backpressure rather than a provider
/// failure: it surfaces as <see cref="StorageRateLimitedException"/> ("Dropbox request queue is full"),
/// which callers may come back from, but the adapter never retries it itself — retrying a full queue only
/// makes it fuller.</para>
///
/// <para>A request with a body (a <c>files/upload</c>, an <c>upload_session/append_v2</c>) is never retried: the caller's content
/// stream is forward-only, so a second attempt would send a truncated body. Those failures surface to the
/// caller, which re-sends (FS §6.2).</para>
///
/// <para>Every exception leaving <see cref="ExecuteAsync"/> is a <see cref="StorageException"/>, and only
/// the caller's own cancellation passes through as <see cref="OperationCanceledException"/>.</para></summary>
internal sealed class DropboxPipeline : IDisposable
{
    private readonly ConcurrencyLimiter _limiter;
    private readonly ResiliencePipeline _inner;
    private readonly ResiliencePipeline _retry;
    private bool _disposed;

    public DropboxPipeline(DropboxResilienceOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var time = timeProvider ?? TimeProvider.System;

        // Constructed here rather than through `AddConcurrencyLimiter(options)` so the pipeline can give it
        // back: it is this partition's alone and dies with the adapter.
        _limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = options.ConcurrencyLimit,
            QueueLimit = options.QueueLimit,
        });

        _inner = new ResiliencePipelineBuilder { TimeProvider = time }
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
            : new ResiliencePipelineBuilder { TimeProvider = time }
                .AddRetry(new RetryStrategyOptions
                {
                    ShouldHandle = args => ValueTask.FromResult(IsProviderFailure(args.Outcome.Exception, args.Context.CancellationToken)),
                    MaxRetryAttempts = options.MaxAttempts - 1,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = options.BaseDelay,
                    MaxDelay = options.MaxDelay,
                    DelayGenerator = args => ValueTask.FromResult(RetryAfter(args.Outcome.Exception, options.MaxDelay)),
                })
                .Build();
    }

    /// <summary>True once <see cref="Dispose"/> has run. The adapter that owns this pipeline is finished
    /// with it at that point, and every call through it is refused.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>Gives this partition's concurrency limiter back. Idempotent, and the pipeline refuses work
    /// afterwards rather than failing somewhere inside Polly.</summary>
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
                    async outerToken => await _inner.ExecuteAsync(
                        async token => await action(token).ConfigureAwait(false), outerToken).ConfigureAwait(false),
                    ct).ConfigureAwait(false)
                : await _inner.ExecuteAsync(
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
            throw DropboxErrors.Map(ex, operation);
        }
    }

    /// <summary>The wait Dropbox asked for, capped at the ladder's own ceiling, or null to let the jittered
    /// ladder decide.</summary>
    private static TimeSpan? RetryAfter(Exception? ex, TimeSpan ceiling)
    {
        if (DropboxErrors.RetryAfter(ex) is not { } wait)
        {
            return null;
        }

        return wait > ceiling ? ceiling : wait;
    }

    /// <summary>What the retry and the breaker both count as a provider failure. The caller's own
    /// cancellation is not one: a client hanging up says nothing about Dropbox, and counting it would let a
    /// handful of cancelled requests open the circuit on a healthy account for the whole break duration. A
    /// cancellation the caller did not ask for is the HTTP client's request timeout and still counts
    /// (DS §5.4).
    ///
    /// <para>A limiter rejection is not one either, even though the exception it maps to is retryable for
    /// the CALLER: it says this process already has more Dropbox work queued than it agreed to hold, and
    /// the provider was never asked.</para></summary>
    private static bool IsProviderFailure(Exception? ex, CancellationToken callerToken) =>
        ex is not null
        && !(ex is OperationCanceledException && callerToken.IsCancellationRequested)
        && ex is not RateLimiterRejectedException
        && DropboxErrors.IsRetryable(ex);
}
