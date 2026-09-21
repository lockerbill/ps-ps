using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>/v1/jobs</c> (task-2-brief.md step 7; FS §13, §16), driven through the real server with a
/// test-only job handler registered in DI.</summary>
public sealed class JobsApiTests : IAsyncLifetime
{
    private const string Kind = TestJobHandler.TestKind;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private PspsFactory _factory = null!;
    private readonly TestJobHandler _handler = new(Kind);

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o => o.ConfigureServices = services => services.AddSingleton<IJobHandler>(_handler));

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    /// <summary>Enqueues through the server's own <see cref="JobService"/> — there is no public enqueue
    /// endpoint (jobs are created by the operations that need them, from M6 Task 5 on).</summary>
    private async Task<Job> EnqueueAsync(CancellationToken ct, params string[] lockedPrefixes)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<JobService>();
        return await jobs.EnqueueAsync(
            new EnqueueJob(Kind, new { path = "/photos" }, [], [.. lockedPrefixes.Select(VirtualPath.Parse)]),
            ct);
    }

    private static async Task<JsonElement> WaitForStatusAsync(HttpClient client, string id, string status, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/v1/jobs/{id}", ct);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (json.GetProperty("status").GetString() == status)
            {
                return json;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException($"Job '{id}' never reached '{status}'.");
    }

    /// <summary>Polls until the row itself carries a progress checkpoint, rather than asserting on it the
    /// instant a status poll happens to observe <c>running</c> — the status flip and the checkpoint write are
    /// two separate writes, so a poll that catches the first is not guaranteed to see the second yet.</summary>
    private static async Task<JsonElement> WaitForProgressAsync(HttpClient client, string id, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/v1/jobs/{id}", ct);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (json.TryGetProperty("progress", out var progress) && progress.ValueKind != JsonValueKind.Null)
            {
                return json;
            }

            await Task.Delay(25, ct);
        }

        throw new TimeoutException($"Job '{id}' never reported progress.");
    }

    [Fact]
    public async Task List_is_empty_on_a_fresh_server()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/jobs", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        json.GetProperty("items").GetArrayLength().Should().Be(0);
        json.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task An_enqueued_job_appears_in_the_list_with_its_params_and_progress()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        _handler.Body = async (jobCtx, innerCt) =>
        {
            await jobCtx.CheckpointAsync(new { index = 1 }, new JobProgress(1, 2, 10, 20, "photos/a.jpg"), innerCt);
            await gate.Task;
        };

        var job = await EnqueueAsync(ct);
        using var client = _factory.CreateClient();

        var running = await WaitForStatusAsync(client, job.Id, "running", ct);
        running.GetProperty("kind").GetString().Should().Be(Kind);
        running.GetProperty("params").GetProperty("path").GetString().Should().Be("/photos");
        running.GetProperty("startedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        running.GetProperty("cancelRequested").GetBoolean().Should().BeFalse();

        // The status flip to "running" and the checkpoint's progress write are two separate writes; wait for
        // the row to actually carry progress rather than asserting on whichever poll first saw "running".
        var withProgress = await WaitForProgressAsync(client, job.Id, ct);
        var progress = withProgress.GetProperty("progress");
        progress.GetProperty("done").GetInt64().Should().Be(1);
        progress.GetProperty("total").GetInt64().Should().Be(2);
        progress.GetProperty("bytesDone").GetInt64().Should().Be(10);
        progress.GetProperty("bytesTotal").GetInt64().Should().Be(20);
        progress.GetProperty("currentItem").GetString().Should().Be("photos/a.jpg");

        using var listResponse = await client.GetAsync($"/v1/jobs?kind={Kind}", ct);
        var list = await listResponse.Content.ReadFromJsonAsync<JsonElement>(ct);
        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Contain(job.Id);

        gate.SetResult();
        await WaitForStatusAsync(client, job.Id, "succeeded", ct);
    }

    [Fact]
    public async Task Progress_is_null_before_the_first_checkpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync($"/v1/jobs/{job.Id}", ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);

        json.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Get_of_an_unknown_id_is_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/jobs/j_00000000000000000000000000", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("NotFound");
    }

    [Fact]
    public async Task Cancel_needs_admin_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);

        var rwKey = await _factory.CreateKeyAsync(ApiScope.Rw);
        using var rwClient = _factory.CreateClient(rwKey);

        using var response = await rwClient.PostAsync($"/v1/jobs/{job.Id}/cancel", null, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Listing_is_allowed_for_a_read_only_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var roKey = await _factory.CreateKeyAsync(ApiScope.Ro);
        using var roClient = _factory.CreateClient(roKey);

        using var response = await roClient.GetAsync("/v1/jobs", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cancel_returns_the_cancelled_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var stop = new TaskCompletionSource();
        _handler.Body = async (jobCtx, innerCt) =>
        {
            while (!await jobCtx.IsCancelRequestedAsync(innerCt))
            {
                await Task.Delay(20, innerCt);
            }

            stop.TrySetResult();
            throw new OperationCanceledException();
        };

        var job = await EnqueueAsync(ct);
        using var client = _factory.CreateClient();
        await WaitForStatusAsync(client, job.Id, "running", ct);

        using var response = await client.PostAsync($"/v1/jobs/{job.Id}/cancel", null, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        json.GetProperty("cancelRequested").GetBoolean().Should().BeTrue();

        await stop.Task.WaitAsync(Timeout, ct);
        var cancelled = await WaitForStatusAsync(client, job.Id, "cancelled", ct);
        cancelled.GetProperty("finishedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_row_with_unreadable_params_still_lists()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        _handler.Body = (_, _) => gate.Task;

        var job = await EnqueueAsync(ct);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IJobRepository>();
            var stored = await repo.GetByIdAsync(job.Id, ct);
            stored!.ParamsJson = "not json";
            await repo.UpdateAsync(stored, ct);
        }

        using var client = _factory.CreateClient();
        using var response = await client.GetAsync($"/v1/jobs/{job.Id}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        json.GetProperty("params").ValueKind.Should().Be(JsonValueKind.Object);

        gate.SetResult();
    }

    [Fact]
    public async Task A_malformed_cursor_is_a_400_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/jobs?cursor=!!!not-base64!!!", ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task A_locked_prefix_makes_a_write_under_it_a_409_JobConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        _handler.Body = (_, _) => gate.Task;

        await EnqueueAsync(ct, "/photos");
        using var client = _factory.CreateClient();

        using var response = await client.PutContentAsync("/photos/a.txt", "hello"u8.ToArray(), ct: ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("JobConflict");

        gate.SetResult();
    }
}
