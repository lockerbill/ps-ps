using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps migrate ps:/path --to &lt;partition&gt;</c> (FS §9, §17). Migration is always a job, so the
/// command waits for it and reports what moved; <c>--no-wait</c> prints the job id instead, and a job that did
/// not succeed exits non-zero with the job's own error.</summary>
public sealed class MigrateCommandTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        await _factory.AddLocalFsPartitionAsync("local-2");
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync(string path, byte[] payload)
    {
        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync(
            path, payload, request => request.Headers.Add("X-Psps-Partition", "local-1"), Ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Migrate_waits_and_says_what_moved_where()
    {
        await SeedAsync("/vol/cli-migrate.bin", TestData.RandomBytes(2048, seed: 51));

        var run = await _cli.RunAsync(Ct, "migrate", "ps:/vol/cli-migrate.bin", "--to", "local-2");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("migrated /vol/cli-migrate.bin → local-2 (2048 bytes)");

        File.Exists(Path.Combine(_factory.PartitionDir("local-2"), "ps-ps", "vol", "cli-migrate.bin")).Should().BeTrue();
    }

    [Fact]
    public async Task No_wait_prints_the_job_id_and_returns_at_once()
    {
        await SeedAsync("/vol/cli-migrate-nowait.bin", TestData.RandomBytes(512, seed: 52));

        var run = await _cli.RunAsync(Ct, "migrate", "ps:/vol/cli-migrate-nowait.bin", "--to", "local-2", "--no-wait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
        run.Out.Should().NotContain("migrated");

        var watched = await _cli.RunAsync(Ct, "jobs", "watch", run.Out.Trim()["job ".Length..]);
        watched.Exit.Should().Be(ExitCodes.Ok, watched.Err);
    }

    [Fact]
    public async Task An_unknown_partition_exits_non_zero_before_any_job_exists()
    {
        await SeedAsync("/vol/cli-migrate-nowhere.bin", TestData.RandomBytes(128, seed: 53));

        var run = await _cli.RunAsync(Ct, "migrate", "ps:/vol/cli-migrate-nowhere.bin", "--to", "local-9");

        run.Exit.Should().NotBe(ExitCodes.Ok);
        run.Err.Should().Contain("local-9");
    }

    /// <summary>A job that fails after the CLI has started waiting must still reach the user: the command
    /// exits non-zero and prints the job's own error, rather than reporting a migration that never happened.
    /// The failure here is a target with no room, which the enqueue does not check because capacity is a
    /// run-time fact.</summary>
    [Fact]
    public async Task A_failed_job_exits_non_zero_with_the_jobs_error()
    {
        await _factory.AddLocalFsPartitionAsync("local-tiny", capacityBytes: 1024);
        await SeedAsync("/vol/cli-migrate-fails.bin", TestData.RandomBytes(8192, seed: 54));

        var run = await _cli.RunAsync(Ct, "migrate", "ps:/vol/cli-migrate-fails.bin", "--to", "local-tiny");

        run.Exit.Should().NotBe(ExitCodes.Ok);
        run.Err.Should().Contain("failed").And.Contain("local-tiny");
        run.Out.Should().NotContain("migrated");
    }

    [Fact]
    public async Task Json_output_prints_the_terminal_job()
    {
        await SeedAsync("/vol/cli-migrate-json.bin", TestData.RandomBytes(300, seed: 55));

        var run = await _cli.RunAsync(Ct, "--json", "migrate", "ps:/vol/cli-migrate-json.bin", "--to", "local-2");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("\"kind\": \"migrate\"").And.Contain("\"status\": \"succeeded\"");
    }
}
