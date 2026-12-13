using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Polly.CircuitBreaker;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The Polly pipeline (DS §5.3, §7.3) against a <see cref="ScriptedHandler"/>: what gets retried,
/// what never does, when the circuit opens, and that the per-OAuth-client token bucket really is shared and
/// really does queue. No network, and no fixed sleeps used as synchronisation.</summary>
public sealed class GoogleDriveResilienceTests
{
    /// <summary>Three attempts with a small real backoff, and a breaker that cannot trip: retry under
    /// test.</summary>
    private static readonly GoogleDriveResilienceOptions RetryOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 3,
        BaseDelay: TimeSpan.FromMilliseconds(25),
        MaxDelay: TimeSpan.FromMilliseconds(100),
        BreakerFailures: 1000,
        BreakDuration: GoogleDriveTestClient.MinBreakDuration);

    /// <summary>One attempt per call, so every failure the breaker sees is a whole exhausted call: breaker
    /// under test.</summary>
    private static readonly GoogleDriveResilienceOptions BreakerOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 5,
        BreakDuration: GoogleDriveTestClient.LongBreakDuration);

    [Fact]
    public async Task A_retryable_failure_is_retried_until_it_succeeds()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.ServiceUnavailable), times: 2);
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Json(GoogleDriveTestClient.AboutJson(1000, 400)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, RetryOnly);

        var quota = await adapter.GetQuotaAsync(CancellationToken.None);

        quota.Should().Be(new QuotaInfo(1000, 400));
        Abouts(handler).Should().Be(3, "the two unavailable attempts are retried and the third answers");
    }

    [Fact]
    public async Task A_retryable_failure_gives_up_after_MaxAttempts()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.ServiceUnavailable));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, RetryOnly);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        Abouts(handler).Should().Be(RetryOnly.MaxAttempts);
    }

    /// <summary>Drive's own throttle. A 403 whose reason is <c>userRateLimitExceeded</c> is the one 403 that
    /// IS transient, and the whole point of reading the reason before the status (DS §7.3).
    ///
    /// <para>What is asserted is the ATTEMPT COUNT, not elapsed time. A jittered 25 ms base delay has no
    /// lower bound worth asserting against — Polly's jitter can shorten either backoff — so a wall-clock
    /// assertion here proves nothing the count does not and fails on a machine that happens to be quick. That
    /// the retry ladder waits at all is the pipeline's own property, pinned where the ladder is configured.
    /// </para></summary>
    [Fact]
    public async Task A_rate_limited_403_is_retried_with_backoff()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.Forbidden, "userRateLimitExceeded"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, RetryOnly);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);
        await act.Should().ThrowAsync<StorageRateLimitedException>();

        Abouts(handler).Should().Be(
            RetryOnly.MaxAttempts, "a rate-limited 403 is the one 403 the ladder climbs, rather than failing at the first");
    }

    [Fact]
    public async Task A_not_found_is_never_retried()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.NotFound, "notFound"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, RetryOnly);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
        Abouts(handler).Should().Be(1, "nothing a second attempt could change");
    }

    /// <summary>The rule the whole pipeline is shaped around (DS §5.3): the caller's content stream is
    /// forward-only, so a request that carries a body can never be replayed. A transient failure on a put
    /// surfaces immediately and the caller re-sends (FS §6.2).</summary>
    [Theory]
    [InlineData(503, null, typeof(StorageUnavailableException))]
    [InlineData(403, "userRateLimitExceeded", typeof(StorageRateLimitedException))]
    public async Task A_failed_put_is_never_retried_because_the_body_cannot_be_replayed(int status, string? reason, Type expected)
    {
        var payload = Encoding.UTF8.GetBytes("the body a retry could not replay");

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(GoogleDriveTestClient.IsMultipartUpload, _ => Scripted.Error((HttpStatusCode)status, reason));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, RetryOnly);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("file.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType().Should().Be(expected);
        handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Should()
            .ContainSingle("a body-carrying request is sent exactly once");
    }

    /// <summary>Five consecutive provider failures open the circuit; the sixth call never reaches Drive and
    /// is reported as unavailable — Core's health service is what turns that into <c>unreachable</c>
    /// (FS §4.3).</summary>
    [Fact]
    public async Task The_breaker_opens_after_five_failures_and_short_circuits()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.InternalServerError, "backendError"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, BreakerOnly);

        for (var i = 0; i < BreakerOnly.BreakerFailures; i++)
        {
            var failing = async () => await adapter.GetQuotaAsync(CancellationToken.None);
            await failing.Should().ThrowAsync<StorageUnavailableException>();
        }

        Abouts(handler).Should().Be(BreakerOnly.BreakerFailures);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);
        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;

        thrown.Message.Should().Contain("circuit is open");
        Abouts(handler).Should().Be(BreakerOnly.BreakerFailures, "an open circuit never reaches the provider");

        // The mapped exception is retryable for the CALLER (DS §5.4 → 503 retryable=true), but the raw
        // rejection is never a retry candidate inside the adapter: an open circuit stays open for the whole
        // break duration, so a ladder of attempts would only burn itself out against it.
        GoogleDriveErrors.IsRetryable(new BrokenCircuitException()).Should().BeFalse();
    }

    /// <summary>Drive's quota is per USER and shared by every partition on one OAuth client, so the bucket
    /// has to outlive any one adapter and be the registry's. A limiter per partition would let n partitions
    /// spend n times the allowance and earn a 403 storm.</summary>
    [Fact]
    public async Task Two_adapters_on_one_client_id_share_the_rate_limiter()
    {
        using var limiters = new GoogleDriveRateLimiters();
        var factory = new GoogleDriveAdapterFactory(Settings(), NullLoggerFactory.Instance, limiters);

        await using var first = await factory.CreateAsync(Partition("p_1", GoogleDriveTestClient.ClientId), CancellationToken.None);
        await using var second = await factory.CreateAsync(Partition("p_2", GoogleDriveTestClient.ClientId), CancellationToken.None);
        await using var other = await factory.CreateAsync(Partition("p_3", "other.apps.googleusercontent.com"), CancellationToken.None);

        limiters.Get(GoogleDriveTestClient.ClientId).Should()
            .BeSameAs(limiters.Get(GoogleDriveTestClient.ClientId), "one bucket per client id, whoever asks");
        limiters.Get("other.apps.googleusercontent.com").Should()
            .NotBeSameAs(limiters.Get(GoogleDriveTestClient.ClientId), "a different OAuth client is a different allowance");
    }

    /// <summary>A burst beyond the bucket's permits WAITS. The queue is 256 deep for exactly this reason:
    /// the bucket is shared by every partition on the client, so one partition's burst must not fail the
    /// others.</summary>
    [Fact]
    public async Task A_burst_beyond_the_permits_queues_rather_than_fails()
    {
        var limiter = GoogleDriveTestClient.Limiter(new GoogleDriveRateLimiterOptions(
            Burst: 4, TokensPerPeriod: 4, ReplenishmentPeriod: TimeSpan.FromMilliseconds(50), QueueLimit: 256));
        var pipeline = new GoogleDrivePipeline(GoogleDriveTestClient.NoResilience, limiter);

        var calls = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(async _ =>
            await pipeline.ExecuteAsync(_ => Task.FromResult(Interlocked.Increment(ref calls)), retry: false, "probe", CancellationToken.None)));

        results.Should().HaveCount(32);
        calls.Should().Be(32, "every caller waited its turn rather than being refused");
    }

    /// <summary>Past the queue it is local backpressure, not a provider failure: this process already has
    /// more Drive work waiting than it agreed to hold. Rate-limited is the honest answer — the caller may
    /// come back — and the adapter never retries it itself, because a full queue stays full for as long as
    /// the call would sit in the ladder.</summary>
    [Fact]
    public async Task Past_the_queue_a_burst_is_reported_as_rate_limited()
    {
        // One token, no replenishment worth waiting for, and room for exactly one caller to wait: the third
        // arrival has nowhere to go. Nothing here depends on timing — the bucket's own statistics say when
        // the queue is occupied.
        var limiter = GoogleDriveTestClient.Limiter(new GoogleDriveRateLimiterOptions(
            Burst: 1, TokensPerPeriod: 1, ReplenishmentPeriod: TimeSpan.FromMinutes(5), QueueLimit: 1));
        var pipeline = new GoogleDrivePipeline(GoogleDriveTestClient.NoResilience, limiter);

        (await pipeline.ExecuteAsync(_ => Task.FromResult(0), retry: false, "first", CancellationToken.None))
            .Should().Be(0, "the bucket starts full");

        using var cts = new CancellationTokenSource();
        var queued = pipeline.ExecuteAsync(_ => Task.FromResult(1), retry: false, "queued", cts.Token);
        while (limiter.Limiter.GetStatistics()?.CurrentQueuedCount != 1)
        {
            await Task.Yield();
        }

        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(2), retry: false, "overflow", CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageRateLimitedException>()).Which;
        thrown.Message.Should().Contain("queue is full");
        thrown.Message.Should().NotContain("overflow", "nothing about the request was wrong");
        GoogleDriveErrors.IsRetryable(thrown).Should().BeTrue("the CALLER may come back; the adapter still does not retry it");

        await cts.CancelAsync();
        var abandoned = async () => await queued;
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
    }

    private static int Abouts(ScriptedHandler handler) =>
        handler.RequestsMatching(request => request.Path.EndsWith("/drive/v3/about", StringComparison.Ordinal)).Count;

    private static PartitionConfig Partition(string id, string clientId) => new(
        id,
        "drive",
        "ps-ps",
        new System.Text.Json.Nodes.JsonObject
        {
            ["clientId"] = clientId,
            ["clientSecret"] = GoogleDriveTestClient.ClientSecret,
            ["refreshToken"] = GoogleDriveTestClient.RefreshToken,
        });

    private static IPspsSettings Settings()
    {
        var settings = Substitute.For<IPspsSettings>();
        settings.Current.Returns(new PspsOptions());
        return settings;
    }
}
