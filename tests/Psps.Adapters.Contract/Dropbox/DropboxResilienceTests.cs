using System.Net;
using System.Text;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>The Polly pipeline (DS §5.3, §7.5) against a <see cref="ScriptedHandler"/>: what gets retried,
/// what never does, when the circuit opens, and that Dropbox's own <c>Retry-After</c> beats the jittered
/// ladder. No network and no wall-clock sleeps — the backoff runs on a
/// <see cref="RecordingTimeProvider"/>.</summary>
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

    private static readonly Func<HttpRequestMessage, bool> Probe =
        DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/probe.bin");

    private static int Stats(ScriptedHandler handler) =>
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Count;

    private static int Usage(ScriptedHandler handler) =>
        handler.RequestsMatching(DropboxTestClient.WasRpc("users/get_space_usage")).Count;
}
