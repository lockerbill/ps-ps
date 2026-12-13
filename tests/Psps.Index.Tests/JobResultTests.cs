using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;

namespace Psps.Index.Tests;

/// <summary>M8 adds <c>jobs.result_json</c> (DS §3.2): the report a finished rescan, scrub, drain, rebalance
/// or snapshot leaves behind, which <c>GET /v1/jobs/{id}</c> hands back as <c>result</c>.</summary>
public sealed class JobResultTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Job NewJob() => new()
    {
        Id = Id.New(Id.Job),
        Kind = JobKinds.Rescan,
        Status = JobStatus.Running,
        ParamsJson = "{}",
        PartitionIdsJson = "[]",
        LockedPrefixesJson = "[]",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task ResultJson_is_null_until_something_sets_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob();
        await jobs.AddAsync(job, ct);

        (await jobs.GetByIdAsync(job.Id, ct))!.ResultJson.Should().BeNull();
    }

    [Fact]
    public async Task ResultJson_round_trips_through_the_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob();
        await jobs.AddAsync(job, ct);

        job.ResultJson = """{"Imported":3,"Missing":0}""";
        await jobs.UpdateAsync(job, ct);

        using var reader = fixture.CreateScope();
        var stored = await reader.ServiceProvider.GetRequiredService<IJobRepository>().GetByIdAsync(job.Id, ct);
        stored!.ResultJson.Should().Be("""{"Imported":3,"Missing":0}""");
    }

    [Fact]
    public async Task TryTransitionAsync_can_write_the_result_in_the_same_conditional_write_as_the_status()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var job = NewJob();
        await jobs.AddAsync(job, ct);

        var moved = await jobs.TryTransitionAsync(
            job.Id,
            JobStatus.Running,
            JobStatus.Succeeded,
            j => j.ResultJson = """{"Moved":7}""",
            ct);

        moved.Should().NotBeNull();
        moved!.ResultJson.Should().Be("""{"Moved":7}""");

        using var reader = fixture.CreateScope();
        var stored = await reader.ServiceProvider.GetRequiredService<IJobRepository>().GetByIdAsync(job.Id, ct);
        stored!.Status.Should().Be(JobStatus.Succeeded);
        stored.ResultJson.Should().Be("""{"Moved":7}""");
    }
}
