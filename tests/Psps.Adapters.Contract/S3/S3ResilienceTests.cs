using System.Diagnostics;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>The Polly pipeline (DS §5.3) against a fake <see cref="IAmazonS3"/>: what gets retried, what
/// never does, when the circuit opens and closes again, and that the concurrency limiter really caps
/// requests in flight. No network, no Docker, and no fixed sleeps used as synchronisation — the one
/// time-dependent fact (the circuit closing) is waited for by polling the outcome.</summary>
public sealed class S3ResilienceTests
{
    private static readonly ProviderPath Path = ProviderPath.Parse("dir/file.bin");

    /// <summary>Six attempts with no backoff at all, and a breaker that cannot trip: retry under test.</summary>
    private static readonly S3ResilienceOptions RetryOnly =
        new(MaxAttempts: 6, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 1000, S3ErrorMappingTests.MinBreakDuration);

    /// <summary>A break nothing here ever waits out: a test that opens the circuit asserts that it STAYS
    /// open, so the duration only has to outlast the test. The 500 ms floor is shorter than the gap between
    /// opening the circuit and asserting on it (five awaited assertions, JIT-ing on the first run after a
    /// build), which lets the breaker half-open and the next call reach the provider — a failure with nothing
    /// to do with the breaker. The one test that genuinely waits for the circuit to CLOSE declares its own
    /// short break below.</summary>
    private static readonly TimeSpan LongBreakDuration = TimeSpan.FromSeconds(30);

    /// <summary>One attempt per call, so every failure the breaker sees is a whole exhausted call: breaker
    /// under test.</summary>
    private static readonly S3ResilienceOptions BreakerOnly =
        new(MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 5, LongBreakDuration);

    /// <summary>The same breaker, but with a break short enough to be waited out on purpose — the only test
    /// in the suite that wants the circuit to close again while it watches.</summary>
    private static readonly S3ResilienceOptions BreakerThatReopens =
        new(MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 5, S3ErrorMappingTests.MinBreakDuration);

    [Fact]
    public async Task A_retryable_failure_is_retried_until_it_succeeds()
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                calls++;
                return calls <= 2
                    ? throw S3ErrorMappingTests.S3Failure("SlowDown", 503)
                    : Task.FromResult(Head(size: 42));
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, RetryOnly);

        var info = await adapter.StatAsync(Path, CancellationToken.None);

        info.Should().NotBeNull();
        info!.Size.Should().Be(42);
        calls.Should().Be(3, "the two throttled attempts are retried and the third answers");
    }

    [Fact]
    public async Task A_retryable_failure_gives_up_after_MaxAttempts()
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                calls++;
                throw S3ErrorMappingTests.S3Failure("SlowDown", 503);
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, RetryOnly);

        var act = async () => await adapter.StatAsync(Path, CancellationToken.None);

        await act.Should().ThrowAsync<StorageRateLimitedException>();
        calls.Should().Be(RetryOnly.MaxAttempts);
    }

    /// <summary>Ruling (ii): a missing bucket is reported as a provider outage — Core has to fall back and
    /// record the health failure — but it is not something a second attempt could fix, so it is retried zero
    /// times AND kept out of the breaker's window. Counting it would trip the circuit on the very first
    /// upload and then answer "the provider circuit is open" for the whole break duration, hiding the real
    /// reason. FS §4.3's three-strikes health rule is what marks the partition unreachable.</summary>
    [Fact]
    public async Task A_missing_bucket_is_never_retried_and_never_opens_the_circuit()
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                calls++;
                throw S3ErrorMappingTests.S3Failure("NoSuchBucket", 404);
            });

        // Retries AND a breaker that would trip after two whole calls: both are under test at once.
        var options = new S3ResilienceOptions(
            MaxAttempts: 6, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 16, BreakerFailures: 2, LongBreakDuration);
        await using var adapter = S3ErrorMappingTests.Adapter(client, options);

        for (var i = 1; i <= 4; i++)
        {
            var act = async () => await adapter.StatAsync(Path, CancellationToken.None);
            var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;
            thrown.Message.Should().Contain("bucket does not exist", "the circuit must never take over the message");
            calls.Should().Be(i, "one call per attempt: a missing bucket is not retried");
        }
    }

    /// <summary>The rule the whole pipeline is shaped around (DS §5.3): the caller's content stream is
    /// forward-only, so a request that carries a body can never be replayed. A transient failure on a put
    /// surfaces immediately, and the caller re-sends (FS §6.2).</summary>
    [Theory]
    [InlineData("InternalError", 500, typeof(StorageUnavailableException))]
    [InlineData("SlowDown", 503, typeof(StorageRateLimitedException))]
    public async Task A_failed_put_is_never_retried_because_the_body_cannot_be_replayed(string code, int status, Type expected)
    {
        var payload = new byte[4096];
        Random.Shared.NextBytes(payload);

        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PutObjectResponse>>(call =>
            {
                calls++;

                // A real provider reads the body and only then answers with the failure, which is exactly
                // the case a replay could not reproduce.
                DrainToEnd(call.Arg<PutObjectRequest>().InputStream);
                throw S3ErrorMappingTests.S3Failure(code, status);
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, RetryOnly);
        using var content = new MemoryStream(payload);

        var act = async () => await adapter.PutAsync(Path, content, payload.Length, new PutOptions(), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(expected);
        calls.Should().Be(1, "a body-carrying request is never retried");
        content.Position.Should().Be(payload.Length, "the body was forwarded once, in full");
    }

    [Fact]
    public async Task The_circuit_opens_after_consecutive_failures_and_health_reports_it()
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                calls++;
                throw S3ErrorMappingTests.S3Failure("InternalError", 500);
            });
        client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns<Task<ListObjectsV2Response>>(_ => Task.FromResult(new ListObjectsV2Response()));

        await using var adapter = S3ErrorMappingTests.Adapter(client, BreakerOnly);

        for (var i = 0; i < BreakerOnly.BreakerFailures; i++)
        {
            var failing = async () => await adapter.StatAsync(Path, CancellationToken.None);
            await failing.Should().ThrowAsync<StorageUnavailableException>();
        }

        calls.Should().Be(BreakerOnly.BreakerFailures);

        var rejected = async () => await adapter.StatAsync(Path, CancellationToken.None);
        (await rejected.Should().ThrowAsync<StorageUnavailableException>()).Which.Message.Should().Contain("circuit");
        calls.Should().Be(BreakerOnly.BreakerFailures, "an open circuit rejects without reaching the provider");

        var health = await adapter.CheckHealthAsync(CancellationToken.None);
        health.Ok.Should().BeFalse();
        health.Error.Should().Contain("circuit");
    }

    /// <summary>The other half of the breaker's contract: it lets the provider back in. Waited for by
    /// polling the outcome rather than by sleeping for the break duration, so a slow machine does not turn
    /// this into a flake.</summary>
    [Fact]
    public async Task The_circuit_closes_again_once_the_provider_recovers()
    {
        var healthy = false;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => healthy
                ? Task.FromResult(Head(size: 7))
                : throw S3ErrorMappingTests.S3Failure("InternalError", 500));

        await using var adapter = S3ErrorMappingTests.Adapter(client, BreakerThatReopens);

        for (var i = 0; i < BreakerThatReopens.BreakerFailures; i++)
        {
            var failing = async () => await adapter.StatAsync(Path, CancellationToken.None);
            await failing.Should().ThrowAsync<StorageUnavailableException>();
        }

        var open = async () => await adapter.StatAsync(Path, CancellationToken.None);
        (await open.Should().ThrowAsync<StorageUnavailableException>()).Which.Message.Should().Contain("circuit");

        healthy = true;
        var info = await PollUntilStatSucceedsAsync(adapter);

        info.Should().NotBeNull();
        info!.Size.Should().Be(7);
    }

    /// <summary>A client hanging up says nothing about the provider. If cancelled calls counted towards the
    /// breaker, a handful of them in a quiet window would open the circuit on a perfectly healthy bucket and
    /// keep every other caller out for the whole break duration.</summary>
    [Fact]
    public async Task Caller_cancellations_never_open_the_circuit()
    {
        var healthy = false;
        var reached = 0;
        CancellationTokenSource? caller = null;
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ =>
            {
                reached++;
                if (healthy)
                {
                    return Task.FromResult(Head(size: 11));
                }

                // The request is in flight when the caller hangs up — the case the breaker must ignore.
                caller!.Cancel();
                throw new OperationCanceledException(caller.Token);
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, BreakerOnly);

        // One more than the breaker's threshold, every one of them the caller's own cancellation.
        for (var i = 0; i < BreakerOnly.BreakerFailures + 1; i++)
        {
            using var cts = new CancellationTokenSource();
            caller = cts;

            var cancelled = async () => await adapter.StatAsync(Path, cts.Token);

            var thrown = (await cancelled.Should().ThrowAsync<OperationCanceledException>()).Which;
            thrown.Should().NotBeAssignableTo<StorageException>();
        }

        healthy = true;
        var info = await adapter.StatAsync(Path, CancellationToken.None);

        info.Should().NotBeNull();
        info!.Size.Should().Be(11, "the circuit stayed closed, so the call reached the provider");
        reached.Should().Be(BreakerOnly.BreakerFailures + 2, "every call, cancelled or not, reached the fake");
    }

    [Fact]
    public async Task The_concurrency_limiter_caps_the_requests_in_flight()
    {
        const int Limit = 2;
        const int Callers = 6;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Set by the delegate that takes the LAST permit, so the assertion below runs at a moment the
        // pipeline itself defined. Waiting on `started` instead would be a race: a caller increments it
        // before it has raised the peak, so the peak could still read 1 when the wait returns.
        var limitInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var peak = 0;
        var started = 0;

        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => BlockedHeadAsync());

        var options = new S3ResilienceOptions(
            MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: Limit, BreakerFailures: 1000, S3ErrorMappingTests.MinBreakDuration);
        await using var adapter = S3ErrorMappingTests.Adapter(client, options);

        var callers = Enumerable.Range(0, Callers)
            .Select(_ => Task.Run(() => adapter.StatAsync(Path, CancellationToken.None)))
            .ToArray();

        // Nothing releases the gate yet, so no permit can come back: the count can only ever go up from here,
        // and it is exactly `Limit` unless the limiter let someone else through.
        await limitInFlight.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Volatile.Read(ref peak).Should().Be(Limit, "the limiter admits no more than its permit count");

        gate.SetResult();
        var results = await Task.WhenAll(callers);

        results.Should().OnlyContain(r => r != null && r.Size == 42);
        Volatile.Read(ref started).Should().Be(Callers, "the queued callers run once the first ones finish");
        Volatile.Read(ref peak).Should().BeLessThanOrEqualTo(Limit);

        async Task<GetObjectMetadataResponse> BlockedHeadAsync()
        {
            Interlocked.Increment(ref started);
            var current = Interlocked.Increment(ref inFlight);
            RaisePeak(ref peak, current);
            if (current >= Limit)
            {
                limitInFlight.TrySetResult();
            }

            try
            {
                await gate.Task.ConfigureAwait(false);
                return Head(size: 42);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }
    }

    /// <summary>M4 review I5, the reason the retry sits OUTSIDE the limiter: a call that is waiting out its
    /// backoff is not using the provider, so it must not be holding a permit either. With one permit, a
    /// second caller queued behind a retrying call has to be admitted the moment the failed attempt returns
    /// the permit — otherwise a single throttled request would stall every other request on the partition for
    /// the whole retry ladder, which is exactly what M5's long-lived GetObject streams cannot afford.
    ///
    /// <para>Proved by the pipeline itself rather than by timing. The retried call fails EVERY attempt until
    /// the second caller has actually been served — the delegate looks at a flag the second caller's own
    /// delegate sets — so the assertion never depends on a <c>Task.Run</c> having reached the limiter before
    /// some other step: whichever attempt takes the freed permit, it gives it straight back, and the
    /// retrying call cannot succeed until the other one has gone through. With the retry INSIDE the limiter
    /// the other caller is never admitted, the ladder runs out, and the test FAILS (it does not hang: the
    /// attempts are bounded and the retried call then throws).</para></summary>
    [Fact]
    public async Task A_retrying_call_releases_the_concurrency_permit_between_attempts()
    {
        const int MaxAttempts = 15;

        var retriedPath = ProviderPath.Parse("dir/retried.bin");
        var firstAttemptReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var retryingWasUnfinished = false;
        Task<ObjectInfo?>? retrying = null;

        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(call =>
                call.Arg<GetObjectMetadataRequest>().Key.EndsWith("retried.bin", StringComparison.Ordinal)
                    ? RetriedAsync()
                    : OtherAsync());

        // One permit, so the second caller can only ever run if the first one gave its permit up. The delays
        // are the window it has to arrive in — every one of them is time the retrying call spends holding
        // nothing at all, which is the property under test.
        var options = new S3ResilienceOptions(
            MaxAttempts,
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(200),
            ConcurrencyLimit: 1,
            BreakerFailures: 1000,
            S3ErrorMappingTests.MinBreakDuration);
        await using var adapter = S3ErrorMappingTests.Adapter(client, options);

        retrying = Task.Run(() => adapter.StatAsync(retriedPath, CancellationToken.None));
        await firstAttemptReached.Task;

        // Queued behind the permit the first attempt is holding — or on its way there; the retried delegate
        // above waits for it either way.
        var other = Task.Run(() => adapter.StatAsync(Path, CancellationToken.None));
        releaseFirstAttempt.SetResult();

        var admitted = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        admitted.Should().BeSameAs(other, "the retrying call released its permit when its attempt failed");
        (await other)!.Size.Should().Be(3);

        retryingWasUnfinished.Should().BeTrue("the second caller was served while the first was still retrying");
        (await retrying)!.Size.Should().Be(9);
        Volatile.Read(ref attempts).Should().BeGreaterThan(1).And.BeLessThan(MaxAttempts);

        async Task<GetObjectMetadataResponse> RetriedAsync()
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstAttemptReached.SetResult();
                await releaseFirstAttempt.Task.ConfigureAwait(false);
                throw S3ErrorMappingTests.S3Failure("SlowDown", 503);
            }

            // Never block while holding the permit: until the other caller has been served, this attempt
            // fails and hands the permit straight back, which is precisely what the pipeline's shape is
            // supposed to make possible.
            if (!otherServed.Task.IsCompleted)
            {
                throw S3ErrorMappingTests.S3Failure("SlowDown", 503);
            }

            return Head(size: 9);
        }

        Task<GetObjectMetadataResponse> OtherAsync()
        {
            retryingWasUnfinished = retrying is { IsCompleted: false };
            otherServed.TrySetResult();
            return Task.FromResult(Head(size: 3));
        }
    }

    /// <summary>The queue in front of the limiter is finite (`QueueLimit`, 64 by default): an unbounded one
    /// answers overload by growing until the process dies, while a bounded one answers it the way S3 itself
    /// does — back off and come back. Overflow is local backpressure, not a provider failure, so it is
    /// reported as <see cref="StorageRateLimitedException"/> (retryable, so Core's placement and the S3
    /// surface treat it like a `SlowDown`) and is never itself retried inside the adapter: retrying a full
    /// queue only makes it fuller.</summary>
    [Fact]
    public async Task A_full_request_queue_is_reported_as_rate_limited_and_is_not_retried()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => BlockedHeadAsync());

        // One permit and no queue at all, and a backoff long enough that a retried rejection could not
        // possibly surface inside the window this test measures.
        var options = new S3ResilienceOptions(
            MaxAttempts: 3, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), ConcurrencyLimit: 1, BreakerFailures: 1000, S3ErrorMappingTests.MinBreakDuration)
        {
            QueueLimit = 0,
        };
        await using var adapter = S3ErrorMappingTests.Adapter(client, options);

        var holding = Task.Run(() => adapter.StatAsync(Path, CancellationToken.None));
        await admitted.Task;

        // Bounded, so a pipeline that queues the call instead of rejecting it fails this test instead of
        // hanging it. Nothing cancels it when the limiter behaves.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stopwatch = Stopwatch.StartNew();
        var rejected = async () => await adapter.StatAsync(Path, deadline.Token);
        var thrown = (await rejected.Should().ThrowAsync<StorageRateLimitedException>()).Which;
        stopwatch.Stop();

        thrown.Message.Should().Be("S3 request queue is full");
        S3Errors.IsRetryable(thrown).Should().BeTrue("the caller may come back — but not from inside the adapter");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "a rejected request is answered at once, never retried through the backoff");

        gate.SetResult();
        (await holding)!.Size.Should().Be(42);

        async Task<GetObjectMetadataResponse> BlockedHeadAsync()
        {
            admitted.TrySetResult();
            await gate.Task.ConfigureAwait(false);
            return Head(size: 42);
        }
    }

    private static void RaisePeak(ref int peak, int candidate)
    {
        var observed = Volatile.Read(ref peak);
        while (candidate > observed)
        {
            var previous = Interlocked.CompareExchange(ref peak, candidate, observed);
            if (previous == observed)
            {
                return;
            }

            observed = previous;
        }
    }

    /// <summary>A health check is a cadence-driven sample, not a request a user waits on: it goes through
    /// the pipeline with <c>retry: false</c>, so one dead endpoint costs one call rather than a full retry
    /// ladder of backoff. <see cref="RetryOnly"/> would happily retry six times if the probe asked for it,
    /// which is exactly what this fact rules out.</summary>
    [Fact]
    public async Task CheckHealthAsync_probes_once_and_reports_the_failure_without_retrying()
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns<Task<ListObjectsV2Response>>(_ =>
            {
                calls++;
                throw S3ErrorMappingTests.S3Failure("SlowDown", 503);
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, RetryOnly);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Ok.Should().BeFalse();
        health.Error.Should().NotBeNullOrEmpty();
        health.Quota.Should().BeNull();
        calls.Should().Be(1, "a health probe samples once; the next check is the retry");
    }

    /// <summary>The probe's exception policy, mirroring Drive's (DS §7.2, §7.3): a refused CREDENTIAL is
    /// thrown, every other provider failure is a report.
    ///
    /// <para>The distinction is <c>HealthService</c>'s. A returned <c>HealthResult(Ok: false)</c> counts
    /// towards the three-strikes breaker with <c>authFailure: false</c>; only a THROWN
    /// <see cref="StorageAuthException"/> records <c>authFailure: true</c> and moves the partition to
    /// <c>unreachable</c> on the first failed sweep (FS §4.3). Revoked or rotated S3 keys are exactly that
    /// case — no later sample fixes them and the user has to supply new ones — so flattening them into a
    /// report would leave an S3 partition retrying a credential that will never work again, and FS §4.2's
    /// `authFailure` would simply never be true for S3.</para></summary>
    [Theory]
    [InlineData("InvalidAccessKeyId")]
    [InlineData("SignatureDoesNotMatch")]
    [InlineData("AccessDenied")]
    public async Task CheckHealthAsync_throws_a_refused_credential_rather_than_reporting_it(string errorCode)
    {
        var calls = 0;
        var client = Substitute.For<IAmazonS3>();
        client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns<Task<ListObjectsV2Response>>(_ =>
            {
                calls++;
                throw S3ErrorMappingTests.S3Failure(errorCode, 403);
            });

        await using var adapter = S3ErrorMappingTests.Adapter(client, RetryOnly);

        var act = async () => await adapter.CheckHealthAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain(errorCode);
        S3ErrorMappingTests.AssertNoCredentialsLeaked(thrown);
        calls.Should().Be(1, "the probe's no-retry policy is unchanged: a refusal is not retried either");
    }

    private static GetObjectMetadataResponse Head(long size) => new()
    {
        ContentLength = size,
        ETag = "\"0123456789abcdef0123456789abcdef\"",
        LastModified = new DateTime(2026, 9, 7, 12, 0, 0, DateTimeKind.Utc),
    };

    private static void DrainToEnd(Stream stream)
    {
        var buffer = new byte[8192];
        while (stream.Read(buffer, 0, buffer.Length) > 0)
        {
            // Counting is the S3BodyStream's job; this fake only has to consume what the SDK would.
        }
    }

    private static async Task<ObjectInfo?> PollUntilStatSucceedsAsync(S3Adapter adapter)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                return await adapter.StatAsync(Path, CancellationToken.None);
            }
            catch (StorageUnavailableException)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }

        throw new TimeoutException("The circuit never closed again.");
    }
}
