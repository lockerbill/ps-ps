using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>The Polly pipeline (DS §5.3, §7.4) against a <see cref="ScriptedHandler"/>: what gets retried,
/// what never does, when the circuit opens, and that Graph's own <c>Retry-After</c> beats the jittered
/// ladder. No network, and no wall-clock sleeps — the backoff runs on a
/// <see cref="RecordingTimeProvider"/>, the client's own timers on a <see cref="FakeTimeProvider"/>.</summary>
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

    // ---- response-wait timer (DS §7.4) --------------------------------------
    //
    // Every timer below runs on a FakeTimeProvider the test moves by hand; nothing waits on the wall clock.
    // Each timeout is long enough that a fact which passes cannot have waited it out against its own 20 s
    // hang guard. The response-wait timeout is set SHORTER than the attempt timeout (100 s by default), so a
    // body-carrying send wrongly put under the attempt bound would not fire when the clock moves by the
    // response wait alone.

    private static readonly TimeSpan ResponseWait = TimeSpan.FromMinutes(1);

    /// <summary>The attempt timeout's own CTS runs on the injected clock, same as the pipeline's backoff
    /// always has. Proven against a ten-MINUTE attempt timeout: moving the clock past it by hand, rather than
    /// waiting the real ten minutes out, is only possible if the timer is actually reading this clock.</summary>
    [Fact(Timeout = 20_000)]
    public async Task The_attempt_timeout_fires_on_the_injected_clock_rather_than_the_wall_clock()
    {
        var fakeTime = new FakeTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(Probe, out var hung);

        await using var adapter = OneDriveTestClient.Adapter(
            handler,
            resilience: OneDriveTestClient.NoResilience with { AttemptTimeout = TimeSpan.FromMinutes(10) },
            clientTimeProvider: fakeTime);

        var pending = adapter.StatAsync(ProviderPath.Parse("probe.bin"), TestContext.Current.CancellationToken);

        await hung;
        fakeTime.Advance(TimeSpan.FromMinutes(10));

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>A simple put whose body Graph has fully received but never answers: the send is unbounded
    /// while the body streams, and bounded by <see cref="OneDriveResilienceOptions.ResponseWaitTimeout"/> only
    /// from the moment the last byte is on the wire.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_simple_put_whose_body_landed_but_was_never_answered_is_unavailable_after_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 9, 8, 7 };
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(OneDriveTestClient.IsGraph(HttpMethod.Put, "/ps-ps/x:/content"), out var hung);

        await using var adapter = OneDriveTestClient.Adapter(
            handler, resilience: OneDriveTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        var pending = adapter.PutAsync(
            ProviderPath.Parse("x"), new MemoryStream(payload), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        await hung;
        time.Advance(ResponseWait);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>The same body-sent-but-unanswered wait, for an upload FRAGMENT — the other body-carrying call
    /// the response-wait timer covers (the fragment PUT to the upload URL is never attempt-bounded, because
    /// <see cref="OneDriveClient.SendRawAsync"/> is called with <c>bounded: false</c> for it).</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_upload_fragment_whose_body_landed_but_was_never_answered_is_unavailable_after_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var handler = OneDriveSession.Script();
        handler.Hang(OneDriveSession.IsUpload(HttpMethod.Put), out var hung);

        await using var adapter = OneDriveSession.Adapter(
            handler, OneDriveTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(
            OneDriveSession.TargetPath, OneDriveSession.PartSize, new PutOptions("text/plain"), TestContext.Current.CancellationToken);

        var pending = live.WritePartAsync(
            1, new MemoryStream(OneDriveSession.TestBytes(OneDriveSession.PartSize, seed: 5)), OneDriveSession.PartSize, TestContext.Current.CancellationToken);

        await hung;
        time.Advance(ResponseWait);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>The third body-carrying call the timer covers: the PUT that COMPLETES an upload session. A
    /// total under one fragment alignment unit leaves the whole part as the carried tail, so
    /// <c>WritePartAsync</c> sends nothing over HTTP and <c>CompleteAsync</c> issues the one PUT this test
    /// hangs — bounded, once it lands, by <see cref="OneDriveResilienceOptions.CompleteAttemptTimeout"/>
    /// rather than the ordinary response-wait timeout. Set shorter than both other timeouts here, so moving
    /// the clock by it alone fires only the right one.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_session_completion_whose_tail_landed_but_was_never_answered_is_unavailable_after_the_complete_attempt_timeout()
    {
        var time = new FakeTimeProvider();
        var completeAttempt = TimeSpan.FromSeconds(30);
        var payload = new byte[] { 1, 2, 3 };

        var handler = OneDriveSession.Script();
        handler.Hang(OneDriveSession.IsUpload(HttpMethod.Put), out var hung);

        await using var adapter = OneDriveSession.Adapter(
            handler, OneDriveTestClient.NoResilience with { CompleteAttemptTimeout = completeAttempt }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(
            OneDriveSession.TargetPath, payload.Length, new PutOptions("text/plain"), TestContext.Current.CancellationToken);

        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, TestContext.Current.CancellationToken);

        var pending = live.CompleteAsync(new CompleteOptions(), TestContext.Current.CancellationToken);

        await hung;
        time.Advance(completeAttempt);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>A slow but live upload fragment body must not be cut off by the response-wait timeout: the
    /// timer only starts once every byte of it is on the wire, so a body that takes longer than
    /// <see cref="OneDriveResilienceOptions.ResponseWaitTimeout"/> to SEND still succeeds. One alignment unit
    /// of a two-unit object: a part smaller than that would be carried whole as the tail and never sent
    /// here at all.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_fragment_whose_body_is_slow_to_send_is_not_cut_off_by_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var payload = OneDriveSession.TestBytes(OneDriveSession.Alignment, seed: 6);
        var total = 2L * OneDriveSession.Alignment;

        var handler = OneDriveSession.Script().AcceptFragments(0, OneDriveSession.Alignment, total);

        await using var adapter = OneDriveSession.Adapter(
            handler, OneDriveTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(
            OneDriveSession.TargetPath, total, new PutOptions("text/plain"), TestContext.Current.CancellationToken);

        var result = await live.WritePartAsync(1, new SlowStream(payload, time, ResponseWait * 2), payload.Length, TestContext.Current.CancellationToken);

        result.PartNumber.Should().Be(1);
        handler.UploadPuts().Should().ContainSingle().Which.Body.Should().Equal(payload, "the fragment really went out");
    }

    /// <summary>The same for a simple put: a body that takes twice the response-wait timeout to send is not
    /// cut off, because the timer starts only once its last byte is on the wire.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_simple_put_whose_body_is_slow_to_send_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 9, 8, 7 };
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/ps-ps/x:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("id-x", "x", size: payload.Length)));

        await using var adapter = OneDriveTestClient.Adapter(
            handler, resilience: OneDriveTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("x"), new SlowStream(payload, time, ResponseWait * 2), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        result.Size.Should().Be(payload.Length);
    }

    /// <summary>The same for the completing PUT, whose tail the session already holds in memory: the wire
    /// is what is slow here, taking twice <see cref="OneDriveResilienceOptions.CompleteAttemptTimeout"/> to
    /// accept the body, and the wait for Graph's answer starts only after that.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_session_completion_whose_tail_is_slow_to_send_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var completeAttempt = TimeSpan.FromMinutes(1);
        var payload = new byte[] { 1, 2, 3 };

        var handler = OneDriveSession.Script();
        handler.SlowToSend(OneDriveSession.IsUpload(HttpMethod.Put), time, completeAttempt * 2);
        handler.On(OneDriveSession.IsUpload(HttpMethod.Put), _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: payload.Length)));

        await using var adapter = OneDriveSession.Adapter(
            handler, OneDriveTestClient.NoResilience with { CompleteAttemptTimeout = completeAttempt }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(
            OneDriveSession.TargetPath, payload.Length, new PutOptions("text/plain"), TestContext.Current.CancellationToken);
        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, TestContext.Current.CancellationToken);

        var result = await live.CompleteAsync(new CompleteOptions(), TestContext.Current.CancellationToken);

        OneDriveRefs.FromRef(result.Ref).Should().Be("01DONE");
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
