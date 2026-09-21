using System.Net;
using System.Text;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>The Polly pipeline (DS §5.3, §7.4) against a <see cref="ScriptedHandler"/>: what gets retried,
/// what never does, when the circuit opens, and that Graph's own <c>Retry-After</c> beats the jittered
/// ladder. No network, and no wall-clock sleeps — the backoff runs on a
/// <see cref="RecordingTimeProvider"/>.</summary>
public sealed class OneDriveResilienceTests
{
    /// <summary>Three attempts and a breaker that cannot trip: retry under test. The base delay is
    /// deliberately enormous, so a delay of exactly the provider's <c>Retry-After</c> cannot be mistaken for
    /// a rung of the ladder.</summary>
    private static readonly OneDriveResilienceOptions RetryOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 3,
        BaseDelay: TimeSpan.FromMinutes(5),
        MaxDelay: TimeSpan.FromMinutes(10),
        BreakerFailures: 1000,
        BreakDuration: OneDriveTestClient.MinBreakDuration);

    /// <summary>One attempt per call, so every failure the breaker sees is a whole exhausted call: breaker
    /// under test.</summary>
    private static readonly OneDriveResilienceOptions BreakerOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 5,
        BreakDuration: OneDriveTestClient.LongBreakDuration);

    [Fact]
    public async Task A_retryable_failure_is_retried_until_it_succeeds()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(Probe, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"), times: 2);
        handler.Always(Probe, _ => Scripted.Json(OneDriveTestClient.ItemJson("id", "probe.bin", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var info = await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        info!.Size.Should().Be(7);
        Stats(handler).Should().Be(3, "the two unavailable attempts are retried and the third answers");
    }

    [Fact]
    public async Task A_retryable_failure_gives_up_after_MaxAttempts()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        Stats(handler).Should().Be(RetryOnly.MaxAttempts);
    }

    /// <summary>A not-found never climbs the ladder — and <c>StatAsync</c> turns it into a null rather than
    /// a failure, which is what makes the request count the thing worth asserting.</summary>
    [Fact]
    public async Task A_not_found_is_never_retried()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        (await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None)).Should().BeNull();
        Stats(handler).Should().Be(1, "nothing a second attempt could change");
    }

    /// <summary>Graph tells a throttled caller how long to wait, and the pipeline obeys it instead of the
    /// jittered ladder. Asserted on the delays the pipeline actually ASKED FOR — the base delay here is five
    /// minutes, so a two-second wait cannot be a rung of the ladder.</summary>
    [Fact]
    public async Task A_retry_after_is_honoured_instead_of_the_jittered_ladder()
    {
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            Probe,
            _ => OneDriveTestClient.GraphError(HttpStatusCode.TooManyRequests, "activityLimitReached", retryAfterSeconds: 2));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageRateLimitedException>();

        Stats(handler).Should().Be(RetryOnly.MaxAttempts);
        time.Delays.Should().HaveCount(RetryOnly.MaxAttempts - 1)
            .And.AllSatisfy(delay => delay.Should().Be(TimeSpan.FromSeconds(2)));
    }

    /// <summary>Without a <c>Retry-After</c> the ladder is what waits, and it waits far longer than the two
    /// seconds the test above pinned — which is how that test knows the header was read.</summary>
    [Fact]
    public async Task Without_a_retry_after_the_ladder_decides()
    {
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageUnavailableException>();

        time.Delays.Should().NotBeEmpty()
            .And.AllSatisfy(delay => delay.Should().BeGreaterThan(TimeSpan.FromSeconds(2)));
    }

    /// <summary>A <c>Retry-After</c> longer than the ladder's own ceiling is capped: a provider (or a proxy)
    /// asking for an hour must not hold one operation for an hour.</summary>
    [Fact]
    public async Task A_retry_after_beyond_the_ceiling_is_capped()
    {
        var capped = RetryOnly with { MaxAttempts = 2, BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(60) };
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            Probe,
            _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable", retryAfterSeconds: 3600));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: capped, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageUnavailableException>();

        time.Delays.Should().ContainSingle().Which.Should().Be(capped.MaxDelay);
    }

    /// <summary>The rule the whole pipeline is shaped around (DS §5.3): the caller's content stream is
    /// forward-only, so a request that carries a body can never be replayed. A transient failure on a put
    /// surfaces immediately and the caller re-sends (FS §6.2).</summary>
    [Theory]
    [InlineData(503, "serviceNotAvailable", typeof(StorageUnavailableException))]
    [InlineData(429, "activityLimitReached", typeof(StorageRateLimitedException))]
    public async Task A_failed_put_is_never_retried_because_the_body_cannot_be_replayed(int status, string code, Type expected)
    {
        var payload = Encoding.UTF8.GetBytes("the body a retry could not replay");

        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/ps-ps/file.bin:/content"),
            _ => OneDriveTestClient.GraphError((HttpStatusCode)status, code, retryAfterSeconds: 1));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("file.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType().Should().Be(expected);
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Put, "/ps-ps/file.bin:/content")).Should()
            .ContainSingle("a body-carrying request is sent exactly once");
    }

    /// <summary>Five consecutive provider failures open the circuit; the sixth call never reaches Graph and
    /// is reported as unavailable — Core's health service is what turns that into <c>unreachable</c>
    /// (FS §4.3).</summary>
    [Fact]
    public async Task The_breaker_opens_after_five_failures_and_short_circuits()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.InternalServerError, "unknownError"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: BreakerOnly);

        for (var i = 0; i < BreakerOnly.BreakerFailures; i++)
        {
            var failing = async () => await adapter.GetQuotaAsync(CancellationToken.None);
            await failing.Should().ThrowAsync<StorageUnavailableException>();
        }

        Drives(handler).Should().Be(BreakerOnly.BreakerFailures);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);
        var thrown = (await act.Should().ThrowAsync<StorageUnavailableException>()).Which;

        thrown.Message.Should().Contain("circuit is open");
        Drives(handler).Should().Be(BreakerOnly.BreakerFailures, "an open circuit never reaches the provider");
    }

    /// <summary>Past the queue it is local backpressure, not a provider failure: this process already has
    /// more OneDrive work waiting than the adapter agreed to hold. Rate-limited is the honest answer — the
    /// caller may come back — and the adapter never retries it itself, because a full queue stays full for as
    /// long as the call would sit in the ladder.</summary>
    [Fact]
    public async Task Past_the_queue_a_burst_is_reported_as_rate_limited()
    {
        // One permit and nowhere to queue, so the second arrival is refused outright. Nothing here depends
        // on timing — the first call is parked on a gate the test opens itself.
        using var pipeline = OneDriveTestClient.Pipeline(OneDriveTestClient.NoResilience with { ConcurrencyLimit = 1, QueueLimit = 0 });
        using var gate = new SemaphoreSlim(0, 1);
        using var entered = new SemaphoreSlim(0, 1);

        var held = pipeline.ExecuteAsync<int>(
            async _ =>
            {
                entered.Release();
                await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                return 0;
            },
            retry: false,
            "held",
            CancellationToken.None).AsTask();

        await entered.WaitAsync(CancellationToken.None);

        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(2), retry: false, "overflow", CancellationToken.None);
        var thrown = (await act.Should().ThrowAsync<StorageRateLimitedException>()).Which;

        thrown.Message.Should().Contain("queue is full");
        thrown.Message.Should().NotContain("overflow", "nothing about the request was wrong");
        OneDriveErrors.IsRetryable(thrown).Should().BeTrue("the CALLER may come back; the adapter still does not retry it");

        gate.Release();
        await held;
    }

    /// <summary>The adapter that owns the pipeline is finished with it once it is disposed, and every call
    /// through it is refused rather than failing somewhere inside Polly.</summary>
    [Fact]
    public async Task A_disposed_pipeline_refuses_work()
    {
        var pipeline = OneDriveTestClient.Pipeline();
        pipeline.Dispose();
        pipeline.Dispose();

        pipeline.IsDisposed.Should().BeTrue();

        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(0), retry: false, "probe", CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    /// <summary>The one endpoint every ladder test drives: a <c>StatAsync</c>. The health probe is the only
    /// drive read that deliberately does NOT retry (DS §7.4), so it cannot stand in for one here; the quota
    /// read does retry, and <c>OneDriveOperationsTests</c> is where that difference is pinned.</summary>
    private static readonly Func<HttpRequestMessage, bool> Probe =
        OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/probe.bin");

    private static int Stats(ScriptedHandler handler) =>
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Get, "/root:/ps-ps/probe.bin")).Count;

    private static int Drives(ScriptedHandler handler) =>
        handler.RequestsMatching(request => request.Uri.Host == OneDriveTestClient.GraphHost
            && request.Path.EndsWith("/me/drive", StringComparison.Ordinal)).Count;
}
