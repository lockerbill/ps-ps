using System.Net;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/jobs/{id}/requeue</c> (FS §13, §16). FS §16 has always said an unfinished folder job
/// is finished by re-queueing it; this is the endpoint that lets an operator do so without hand-editing the
/// index. Admin, like cancel: it starts work again on someone else's behalf.</summary>
public sealed class JobRequeueTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_failed_job_is_accepted_back_into_the_queue_and_runs_to_success()
    {
        using var client = _factory.CreateClient();
        var id = await NewJobAsync(JobKinds.UploadCleanup, JobStatus.Failed, error: "the provider said no");

        using var response = await client.PostAsync($"/v1/jobs/{id}/requeue", null, Ct);

        var accepted = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.UploadCleanup, Ct);
        accepted.Should().Be(id, "a requeue re-uses the job, it does not create a second one");

        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the job's error was: {0}", job.GetProperty("error"));
    }

    [Fact]
    public async Task The_accepted_body_has_no_error_and_no_finish_time_left_on_it()
    {
        using var client = _factory.CreateClient();
        var id = await NewJobAsync("no-such-kind", JobStatus.Cancelled, error: "stopped by the operator");

        using var response = await client.PostAsync($"/v1/jobs/{id}/requeue", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var json = await response.JsonAsync(Ct);
        json.GetProperty("status").GetString().Should().Be("queued");
        json.GetProperty("error").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        json.GetProperty("finishedAt").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        json.GetProperty("cancelRequested").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_succeeded_job_cannot_be_requeued()
    {
        using var client = _factory.CreateClient();
        var id = await NewJobAsync(JobKinds.UploadCleanup, JobStatus.Succeeded);

        using var response = await client.PostAsync($"/v1/jobs/{id}/requeue", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Conflict");
    }

    [Fact]
    public async Task An_unknown_job_is_a_404()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync($"/v1/jobs/{Id.New(Id.Job)}/requeue", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_read_write_key_may_not_requeue()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        var id = await NewJobAsync(JobKinds.UploadCleanup, JobStatus.Failed);

        using var response = await client.PostAsync($"/v1/jobs/{id}/requeue", null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_cli_re_queues_a_failed_job()
    {
        var id = await NewJobAsync("no-such-kind", JobStatus.Failed, error: "the provider said no");
        var cli = new CliRunner(_factory);

        var run = await cli.RunAsync("jobs", "requeue", id);

        run.Exit.Should().Be(0, run.Err);
        run.Out.Should().Contain(id).And.Contain("re-queued");
    }

    /// <summary>A job row straight into the index. A FAILED job is the state under test, and the only other
    /// way to reach it is to break a provider on purpose — which is a different test's subject.</summary>
    private async Task<string> NewJobAsync(string kind, string status, string? error = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();
        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = kind,
            Status = status,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = DateTimeOffset.UtcNow,
            StartedAt = DateTimeOffset.UtcNow,
            FinishedAt = DateTimeOffset.UtcNow,
            Error = error,
            CancelRequested = status == JobStatus.Cancelled,
        };

        await jobs.AddAsync(job, Ct);
        return job.Id;
    }
}
