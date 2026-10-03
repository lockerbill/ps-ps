using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>The Polly pipeline (DS §5.3, §7.5) against a <see cref="ScriptedHandler"/>: what gets retried,
/// what never does, when the circuit opens, and that Dropbox's own <c>Retry-After</c> beats the jittered
/// ladder. No network and no wall-clock sleeps — the backoff runs on a
/// <see cref="RecordingTimeProvider"/>, the client's own timers on a <see cref="FakeTimeProvider"/>.</summary>
public sealed class DropboxResilienceTests
{
    /// <summary>Three attempts and a breaker that cannot trip. The base delay is enormous, so a delay of
    /// exactly the provider's <c>Retry-After</c> cannot be mistaken for a rung of the ladder.</summary>
    private static readonly DropboxResilienceOptions RetryOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 3,
        BaseDelay: TimeSpan.FromMinutes(5),
        MaxDelay: TimeSpan.FromMinutes(10),
        BreakerFailures: 1000,
        BreakDuration: DropboxTestClient.MinBreakDuration);

    private static readonly DropboxResilienceOptions BreakerOnly = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 5,
        BreakDuration: DropboxTestClient.LongBreakDuration);

    [Fact]
    public async Task A_retryable_failure_is_retried_until_it_succeeds()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(Probe, _ => DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable"), times: 2);
        handler.Always(Probe, _ => Scripted.Json(DropboxTestClient.FileJson("id:P", "probe.bin", 7)));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var info = await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        info!.Size.Should().Be(7);
        Stats(handler).Should().Be(3);
    }

    [Fact]
    public async Task A_retryable_failure_gives_up_after_MaxAttempts()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.DropboxError(HttpStatusCode.InternalServerError, "internal_error"));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        Stats(handler).Should().Be(RetryOnly.MaxAttempts);
    }

    /// <summary>A 409 is Dropbox answering the question, not failing to: no ladder, whatever its tag.</summary>
    [Theory]
    [InlineData("path/not_found")]
    [InlineData("path/conflict/file")]
    [InlineData("path/malformed_path")]
    public async Task A_409_is_never_retried(string summary)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.Conflict(summary));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        try
        {
            await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        }
        catch (StorageException)
        {
            // Not what this fact is about.
        }

        Stats(handler).Should().Be(1, "nothing a second attempt could change");
    }

    [Fact]
    public async Task A_retry_after_is_honoured_instead_of_the_jittered_ladder()
    {
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.DropboxError(HttpStatusCode.TooManyRequests, "too_many_requests", retryAfterSeconds: 2));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageRateLimitedException>();

        Stats(handler).Should().Be(RetryOnly.MaxAttempts);
        time.Delays.Should().HaveCount(RetryOnly.MaxAttempts - 1)
            .And.AllSatisfy(delay => delay.Should().Be(TimeSpan.FromSeconds(2)));
    }

    /// <summary>The body's <c>error.retry_after</c> is honoured just the same when there is no header.</summary>
    [Fact]
    public async Task A_retry_after_in_the_body_is_honoured_too()
    {
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            Probe,
            _ => DropboxTestClient.DropboxError(
                HttpStatusCode.TooManyRequests,
                "too_many_requests",
                "{\"reason\":{\".tag\":\"too_many_requests\"},\"retry_after\":3}"));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageRateLimitedException>();

        time.Delays.Should().HaveCount(RetryOnly.MaxAttempts - 1)
            .And.AllSatisfy(delay => delay.Should().Be(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Without_a_retry_after_the_ladder_decides()
    {
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable"));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageUnavailableException>();

        time.Delays.Should().NotBeEmpty()
            .And.AllSatisfy(delay => delay.Should().BeGreaterThan(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task A_retry_after_beyond_the_ceiling_is_capped()
    {
        var capped = RetryOnly with { MaxAttempts = 2, BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(60) };
        var time = new RecordingTimeProvider();
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.DropboxError(HttpStatusCode.TooManyRequests, "too_many_requests", retryAfterSeconds: 3600));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: capped, timeProvider: time);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);
        await act.Should().ThrowAsync<StorageRateLimitedException>();

        time.Delays.Should().ContainSingle().Which.Should().Be(capped.MaxDelay);
    }

    /// <summary>The caller's content stream is forward-only, so an upload is sent exactly once whatever the
    /// provider answers (DS §5.3).</summary>
    [Theory]
    [InlineData(503, "service_unavailable", typeof(StorageUnavailableException))]
    [InlineData(429, "too_many_requests", typeof(StorageRateLimitedException))]
    [InlineData(409, "path/too_many_write_operations", typeof(StorageRateLimitedException))]
    public async Task A_failed_upload_is_never_retried_because_the_body_cannot_be_replayed(int status, string summary, Type expected)
    {
        var payload = Encoding.UTF8.GetBytes("the body a retry could not replay");

        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsContent("files/upload"), _ => DropboxTestClient.DropboxError((HttpStatusCode)status, summary, retryAfterSeconds: 1));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: RetryOnly, timeProvider: new RecordingTimeProvider());

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("file.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType().Should().Be(expected);
        handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Should().ContainSingle();
    }

    [Fact]
    public async Task The_breaker_opens_after_five_failures_and_short_circuits()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.DropboxError(HttpStatusCode.InternalServerError, "internal_error"));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: BreakerOnly);

        for (var i = 0; i < BreakerOnly.BreakerFailures; i++)
        {
            var failing = async () => await adapter.GetQuotaAsync(CancellationToken.None);
            await failing.Should().ThrowAsync<StorageUnavailableException>();
        }

        Usage(handler).Should().Be(BreakerOnly.BreakerFailures);

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);
        (await act.Should().ThrowAsync<StorageUnavailableException>()).Which.Message.Should().Contain("circuit is open");
        Usage(handler).Should().Be(BreakerOnly.BreakerFailures, "an open circuit never reaches the provider");
    }

    /// <summary>A 409 is an answer, not an outage: however many of them arrive, the circuit stays shut.</summary>
    [Fact]
    public async Task Endpoint_errors_never_open_the_circuit()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(Probe, _ => DropboxTestClient.Conflict("path/not_found"));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: BreakerOnly);

        for (var i = 0; i < BreakerOnly.BreakerFailures * 2; i++)
        {
            (await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None)).Should().BeNull();
        }

        Stats(handler).Should().Be(BreakerOnly.BreakerFailures * 2);
    }

    [Fact]
    public async Task Past_the_queue_a_burst_is_reported_as_rate_limited()
    {
        using var pipeline = DropboxTestClient.Pipeline(DropboxTestClient.NoResilience with { ConcurrencyLimit = 1, QueueLimit = 0 });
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
        thrown.Message.Should().NotContain("overflow");
        DropboxErrors.IsRetryable(thrown).Should().BeTrue();

        gate.Release();
        await held;
    }

    [Fact]
    public async Task A_disposed_pipeline_refuses_work()
    {
        var pipeline = DropboxTestClient.Pipeline();
        pipeline.Dispose();
        pipeline.Dispose();

        pipeline.IsDisposed.Should().BeTrue();

        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(0), retry: false, "probe", CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    // ---- response-wait timer (DS §7.5) --------------------------------------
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

        await using var adapter = DropboxTestClient.Adapter(
            handler,
            resilience: DropboxTestClient.NoResilience with { AttemptTimeout = TimeSpan.FromMinutes(10) },
            clientTimeProvider: fakeTime);

        var pending = adapter.StatAsync(ProviderPath.Parse("probe.bin"), TestContext.Current.CancellationToken);

        await hung;
        fakeTime.Advance(TimeSpan.FromMinutes(10));

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>A <c>files/upload</c> whose body Dropbox has fully received but never answers: the send is
    /// unbounded while the body streams, and bounded by
    /// <see cref="DropboxResilienceOptions.ResponseWaitTimeout"/> only once the last byte is on the
    /// wire.</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_upload_whose_body_landed_but_was_never_answered_is_unavailable_after_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 9, 8, 7 };
        var handler = new ScriptedHandler().WithToken();
        handler.Hang(DropboxTestClient.IsContent("files/upload"), out var hung);

        await using var adapter = DropboxTestClient.Adapter(
            handler, resilience: DropboxTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        var pending = adapter.PutAsync(
            ProviderPath.Parse("x"), new MemoryStream(payload), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        await hung;
        time.Advance(ResponseWait);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>The same body-sent-but-unanswered wait, for an <c>upload_session/append_v2</c> — the other
    /// body-carrying call the response-wait timer covers.</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_append_whose_body_landed_but_was_never_answered_is_unavailable_after_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var handler = DropboxSession.Script();
        handler.Hang(DropboxSession.IsSession("append_v2"), out var hung);

        await using var adapter = DropboxSession.Adapter(
            handler, DropboxTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(
            DropboxSession.TargetPath, totalLength: null, new PutOptions(), TestContext.Current.CancellationToken);

        var pending = live.WritePartAsync(
            1, new MemoryStream(DropboxSession.TestBytes(64, seed: 5)), 64, TestContext.Current.CancellationToken);

        await hung;
        time.Advance(ResponseWait);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>The third body-carrying call the timer covers: <c>upload_session/finish</c>. Bounded, once
    /// its (empty) body lands, by <see cref="DropboxResilienceOptions.CompleteAttemptTimeout"/> rather than
    /// the ordinary response-wait timeout — Dropbox assembles the whole object before answering. Set shorter
    /// than both other timeouts here, so moving the clock by it alone fires only the right one.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_finish_whose_body_landed_but_was_never_answered_is_unavailable_after_the_complete_attempt_timeout()
    {
        var time = new FakeTimeProvider();
        var completeAttempt = TimeSpan.FromSeconds(30);
        var handler = DropboxSession.Script();
        handler.AcceptAppends(1);
        handler.Hang(DropboxSession.IsSession("finish"), out var hung);

        await using var adapter = DropboxSession.Adapter(
            handler, DropboxTestClient.NoResilience with { CompleteAttemptTimeout = completeAttempt }, clientTimeProvider: time);

        var payload = DropboxSession.TestBytes(64, seed: 7);
        await using var live = await adapter.BeginUploadAsync(DropboxSession.TargetPath, payload.Length, new PutOptions(), TestContext.Current.CancellationToken);
        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, TestContext.Current.CancellationToken);

        var pending = live.CompleteAsync(new CompleteOptions(), TestContext.Current.CancellationToken);

        await hung;
        time.Advance(completeAttempt);

        var act = async () => await pending;
        await act.Should().ThrowAsync<StorageUnavailableException>();
    }

    /// <summary>A slow but live append body must not be cut off by the response-wait timeout: the timer only
    /// starts once every byte of it is on the wire, so a body that takes longer than
    /// <see cref="DropboxResilienceOptions.ResponseWaitTimeout"/> to SEND still succeeds.</summary>
    [Fact(Timeout = 20_000)]
    public async Task An_append_whose_body_is_slow_to_send_is_not_cut_off_by_the_response_wait_timeout()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 4, 5, 6 };

        var handler = DropboxSession.Script();
        handler.AcceptAppends(1);

        await using var adapter = DropboxSession.Adapter(
            handler, DropboxTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(DropboxSession.TargetPath, totalLength: null, new PutOptions(), TestContext.Current.CancellationToken);

        var result = await live.WritePartAsync(1, new SlowStream(payload, time, ResponseWait * 2), payload.Length, TestContext.Current.CancellationToken);

        result.PartNumber.Should().Be(1);
    }

    /// <summary>The same for a simple <c>files/upload</c>: a body that takes twice the response-wait timeout
    /// to send is not cut off, because the timer starts only once its last byte is on the wire.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_simple_upload_whose_body_is_slow_to_send_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var payload = new byte[] { 9, 8, 7 };
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x", payload.Length, contentHash: DropboxSession.HashOf(payload))));

        await using var adapter = DropboxTestClient.Adapter(
            handler, resilience: DropboxTestClient.NoResilience with { ResponseWaitTimeout = ResponseWait }, clientTimeProvider: time);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("x"), new SlowStream(payload, time, ResponseWait * 2), payload.Length, new PutOptions(), TestContext.Current.CancellationToken);

        result.Size.Should().Be(payload.Length);
    }

    /// <summary>The same for <c>upload_session/finish</c>, whose (empty) body the session builds itself: the
    /// wire is what is slow here, taking twice <see cref="DropboxResilienceOptions.CompleteAttemptTimeout"/>
    /// to accept the request, and the wait for Dropbox's answer starts only after that.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_finish_whose_body_is_slow_to_send_is_not_cut_off()
    {
        var time = new FakeTimeProvider();
        var completeAttempt = TimeSpan.FromMinutes(1);

        var handler = DropboxSession.Script();
        handler.SlowToSend(DropboxSession.IsSession("finish"), time, completeAttempt * 2);
        handler.WithFinish(0, DropboxSession.HashOf([]), id: "id:SLOW");

        await using var adapter = DropboxSession.Adapter(
            handler, DropboxTestClient.NoResilience with { CompleteAttemptTimeout = completeAttempt }, clientTimeProvider: time);

        await using var live = await adapter.BeginUploadAsync(DropboxSession.TargetPath, 0, new PutOptions(), TestContext.Current.CancellationToken);

        var result = await live.CompleteAsync(new CompleteOptions(), TestContext.Current.CancellationToken);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:SLOW"));
    }

    private static readonly Func<HttpRequestMessage, bool> Probe =
        DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/probe.bin");

    private static int Stats(ScriptedHandler handler) =>
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Count;

    private static int Usage(ScriptedHandler handler) =>
        handler.RequestsMatching(DropboxTestClient.WasRpc("users/get_space_usage")).Count;
}
