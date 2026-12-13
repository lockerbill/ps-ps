using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/integrity/scrub</c> and <c>GET /v1/integrity/issues</c> (FS §13). Both are on the
/// admin row: a scrub reads every object on every provider, and the issue list names the paths of files the
/// caller may not otherwise be able to see.</summary>
public sealed class IntegrityEndpointTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options => options.ExtraConfig["Integrity:MetadataScrubSchedule"] = "* * * * *");

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_scrub_request_is_answered_with_the_job_it_started()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/integrity/scrub", new { level = "metadata" }, Ct);

        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.Scrub, Ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the scrub's error was: {0}", job.GetProperty("error"));
    }

    [Fact]
    public async Task A_level_nobody_implements_is_refused_before_a_job_exists()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/integrity/scrub", new { level = "deep" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Validation");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task A_sample_outside_nought_to_a_hundred_is_refused(double sample)
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/integrity/scrub", new { level = "full", samplePercent = sample }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_partition_that_does_not_exist_is_a_404()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/integrity/scrub", new { level = "metadata", partition = "nowhere" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_index_with_nothing_wrong_in_it_lists_no_issues()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/integrity/issues", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.JsonAsync(Ct);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
        body.GetProperty("nextCursor").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task A_read_write_key_may_neither_scrub_nor_read_the_issue_list()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));

        using var scrub = await client.PostAsJsonAsync("/v1/integrity/scrub", new { level = "metadata" }, Ct);
        scrub.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var issues = await client.GetAsync("/v1/integrity/issues", Ct);
        issues.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>DS §8.9: <c>integrity.metadataScrubSchedule</c> is a real scheduler entry, and the server has
    /// a handler registered for the kind it enqueues.</summary>
    [Fact]
    public async Task A_cron_tick_enqueues_the_scheduled_metadata_scrub()
    {
        using var client = _factory.CreateClient();
        var scheduler = _factory.Services.GetRequiredService<SchedulerService>();

        var now = DateTimeOffset.UtcNow;
        await scheduler.RunOnceAsync(now, Ct);
        await scheduler.RunOnceAsync(now.AddMinutes(1).AddSeconds(1), Ct);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            using var listed = await client.GetAsync($"/v1/jobs?kind={JobKinds.Scrub}", Ct);
            listed.EnsureSuccessStatusCode();
            if ((await listed.JsonAsync(Ct)).GetProperty("items").GetArrayLength() > 0)
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail("the scheduled metadata scrub was never enqueued");
    }

    [Fact]
    public void The_server_registers_a_handler_for_the_scrub_kind()
    {
        using var scope = _factory.Services.CreateScope();

        scope.ServiceProvider.GetServices<IJobHandler>().Select(handler => handler.Kind)
            .Should().Contain(JobKinds.Scrub);
    }
}
