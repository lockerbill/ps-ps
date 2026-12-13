using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps jobs list|show|cancel|watch</c> (task-2-brief.md step 7; FS §16, §17), driven in process
/// through <c>Program.RunAsync</c> against a real server with a test-only job handler.</summary>
public sealed class JobsCommandsTests : IAsyncLifetime
{
    private const string Kind = TestJobHandler.TestKind;

    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;
    private readonly TestJobHandler _handler = new(Kind);

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.ConfigureServices = services => services.AddSingleton<IJobHandler>(_handler));
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<Job> EnqueueAsync(CancellationToken ct)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<JobService>()
            .EnqueueAsync(new EnqueueJob(Kind, new { path = "/photos" }, [], []), ct);
    }

    private async Task WaitForStatusAsync(string id, string status, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var job = await scope.ServiceProvider.GetRequiredService<JobService>().GetAsync(id, ct);
            if (job.Status == status)
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException($"Job '{id}' never reached '{status}'.");
    }

    [Fact]
    public async Task Jobs_list_reports_an_empty_queue()
    {
        var run = await _cli.RunAsync(TestContext.Current.CancellationToken, "jobs", "list");

        run.Exit.Should().Be(0);
        run.Out.Should().Contain("no jobs");
    }

    [Fact]
    public async Task Jobs_list_and_show_report_an_enqueued_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        _handler.Body = (_, _) => gate.Task;

        var job = await EnqueueAsync(ct);
        await WaitForStatusAsync(job.Id, "running", ct);

        var list = await _cli.RunAsync(ct, "jobs", "list", "--kind", Kind);
        list.Exit.Should().Be(0);
        list.Out.Should().Contain(job.Id).And.Contain(Kind).And.Contain("running");

        var show = await _cli.RunAsync(ct, "jobs", "show", job.Id);
        show.Exit.Should().Be(0);
        show.Out.Should().Contain(job.Id).And.Contain("status    running");

        var json = await _cli.RunAsync(ct, "--json", "jobs", "show", job.Id);
        json.Exit.Should().Be(0);
        json.Out.Should().Contain("\"kind\"").And.Contain(Kind);

        gate.SetResult();
        await WaitForStatusAsync(job.Id, "succeeded", ct);
    }

    [Fact]
    public async Task Jobs_cancel_reports_the_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        _handler.Body = (_, _) => gate.Task;

        var job = await EnqueueAsync(ct);
        await WaitForStatusAsync(job.Id, "running", ct);

        var run = await _cli.RunAsync(ct, "jobs", "cancel", job.Id);

        run.Exit.Should().Be(0);
        run.Out.Should().Contain(job.Id).And.Contain("cancellation requested");

        gate.SetResult();
    }

    /// <summary>No timers are raced: the handler parks at 1/2 until the watch command has actually READ that
    /// state (the counting handler fires once the CLI's first response has come back), and only then does it
    /// finish. So "watch printed a progress line" is a fact about ordering, not about how long a delay was.</summary>
    [Fact]
    public async Task Jobs_watch_prints_progress_and_exits_zero_on_success()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource();
        _handler.Body = async (jobCtx, innerCt) =>
        {
            await jobCtx.CheckpointAsync(new { i = 1 }, new JobProgress(1, 2, 5, 10, "first"), innerCt);
            await release.Task;
            await jobCtx.CheckpointAsync(new { i = 2 }, new JobProgress(2, 2, 10, 10, "second"), innerCt);
        };

        var job = await EnqueueAsync(ct);
        await WaitForProgressAsync(job.Id, 1, ct);

        // The CLI's first poll is a GET of the job; once its response is back, the "1/2" line is printed, so
        // the handler may finish.
        var polled = 0;
        var cli = new CliRunner((_, key) => CountingClient(key, () =>
        {
            if (Interlocked.Increment(ref polled) == 1)
            {
                release.TrySetResult();
            }
        }));

        var run = await cli.RunAsync(ct, "jobs", "watch", job.Id);

        run.Exit.Should().Be(0);
        run.Out.Should().Contain("1/2").And.Contain("succeeded");
    }

    private HttpClient CountingClient(string? key, Action onResponse)
    {
        var counting = new CountingHandler(onResponse) { InnerHandler = _factory.CreateHandler() };
        var client = new HttpClient(counting) { BaseAddress = new Uri(_factory.BaseAddress) };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", string.IsNullOrEmpty(key) ? _factory.AdminToken : key);
        return client;
    }

    /// <summary>Calls back once each response has come back, so a test can order itself against what the CLI
    /// has already seen rather than against the clock.</summary>
    private sealed class CountingHandler(Action onResponse) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            onResponse();
            return response;
        }
    }

    private async Task WaitForProgressAsync(string id, long done, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var job = await scope.ServiceProvider.GetRequiredService<JobService>().GetAsync(id, ct);
            if (job.ProgressJson?.Contains($"\"Done\":{done}", StringComparison.Ordinal) == true)
            {
                return;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException($"Job '{id}' never reported progress {done}.");
    }

    [Fact]
    public async Task Jobs_watch_exits_non_zero_on_a_failed_job()
    {
        var ct = TestContext.Current.CancellationToken;
        _handler.Body = (_, _) => throw new InvalidOperationException("no good");

        var job = await EnqueueAsync(ct);

        var run = await _cli.RunAsync(ct, "jobs", "watch", job.Id);

        run.Exit.Should().Be(1);
        run.Out.Should().Contain("failed");
        run.Err.Should().Contain("no good");
    }

    [Fact]
    public async Task Jobs_watch_exits_non_zero_on_a_cancelled_job()
    {
        var ct = TestContext.Current.CancellationToken;
        _handler.Body = async (jobCtx, innerCt) =>
        {
            while (!await jobCtx.IsCancelRequestedAsync(innerCt))
            {
                await Task.Delay(20, innerCt);
            }

            throw new OperationCanceledException();
        };

        var job = await EnqueueAsync(ct);
        await WaitForStatusAsync(job.Id, "running", ct);

        var cancel = await _cli.RunAsync(ct, "jobs", "cancel", job.Id);
        cancel.Exit.Should().Be(0);

        var run = await _cli.RunAsync(ct, "jobs", "watch", job.Id);

        run.Exit.Should().Be(1);
        run.Out.Should().Contain("cancelled");
    }
}
