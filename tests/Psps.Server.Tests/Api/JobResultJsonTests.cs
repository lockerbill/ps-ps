using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>GET /v1/jobs/{id}</c> carries the handler's own report as <c>result</c> (FS §16) — what an
/// operator reads a finished rescan, scrub or drain off. It is the raw JSON the handler produced, and it is
/// null for every job that has not succeeded.</summary>
public sealed class JobResultJsonTests : IAsyncLifetime
{
    private const string Kind = "test-result-job";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.CreateDefaultPartition = false;
            options.ConfigureServices = services =>
                services.AddScoped<IJobHandler>(_ => new TestJobHandler(_gate.Task));
        });

    public async ValueTask DisposeAsync()
    {
        _gate.TrySetResult();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_job_shows_no_result_until_it_has_succeeded_and_then_shows_the_handlers_own_json()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // Two jobs on the same declared partition: per-partition exclusivity (DS §8.9) holds the second in
        // `queued` for as long as the first is gated, which is what gives this test a reliably queued job.
        var first = await EnqueueAsync(ct);
        var second = await EnqueueAsync(ct);

        await WaitForStatusAsync(client, first, "running", ct);

        var queued = await JobsHttp.GetAsync(client, second, ct);
        queued.GetProperty("status").GetString().Should().Be("queued");
        queued.GetProperty("result").ValueKind.Should().Be(JsonValueKind.Null, "nothing has finished yet");

        _gate.SetResult();

        var succeeded = await JobsHttp.WaitForTerminalAsync(client, first, ct);
        succeeded.GetProperty("status").GetString().Should().Be("succeeded");
        var result = succeeded.GetProperty("result");
        result.GetProperty("checked").GetInt32().Should().Be(3);
        result.GetProperty("note").GetString().Should().Be("done");
    }

    [Fact]
    public async Task A_failed_job_has_no_result()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        _gate.TrySetResult();

        var id = await EnqueueAsync(ct, fail: true);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, ct);

        job.GetProperty("status").GetString().Should().Be("failed");
        job.GetProperty("result").ValueKind.Should().Be(JsonValueKind.Null);
        job.GetProperty("error").GetString().Should().Be("deliberate test failure");
    }

    private async Task<string> EnqueueAsync(CancellationToken ct, bool fail = false)
    {
        using var scope = _factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<JobService>();
        var job = await jobs.EnqueueAsync(new EnqueueJob(Kind, new TestParams(fail), ["p_result_test"], []), ct);
        return job.Id;
    }

    private static async Task WaitForStatusAsync(HttpClient client, string id, string status, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            var job = await JobsHttp.GetAsync(client, id, ct);
            if (job.GetProperty("status").GetString() == status)
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        throw new TimeoutException($"Job '{id}' never reached '{status}'.");
    }

    private sealed record TestParams(bool Fail);

    private sealed class TestJobHandler(Task gate) : IJobHandler
    {
        public string Kind => JobResultJsonTests.Kind;

        public async Task RunAsync(JobContext ctx, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(ctx);

            await gate.WaitAsync(ct);

            ctx.SetResult(new { @checked = 3, note = "done" });

            if (ctx.Params<TestParams>()?.Fail == true)
            {
                throw new InvalidOperationException("deliberate test failure");
            }
        }
    }
}
