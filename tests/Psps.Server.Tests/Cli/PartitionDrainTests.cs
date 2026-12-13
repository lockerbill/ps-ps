using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition drain</c> and <c>psps partition set-state &lt;p&gt; draining</c> (FS §4.2, §17).
/// Draining is a job, so <c>drain</c> waits for it by default and reports what moved; <c>set-state</c> is the
/// lower-level spelling and only prints the job it started. <c>partition remove</c> is what the drain is FOR,
/// so it is checked on both sides of it.</summary>
public sealed class PartitionDrainTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options => options.CreateDefaultPartition = false);
        // One source partition per test: a PspsFactory is shared by the tests in a class, and a partition
        // this class drains cannot be seeded again afterwards.
        await _factory.AddLocalFsPartitionAsync("drain-wait");
        await _factory.AddLocalFsPartitionAsync("drain-nowait");
        await _factory.AddLocalFsPartitionAsync("drain-state");
        await _factory.AddLocalFsPartitionAsync("drain-remove");
        await _factory.AddLocalFsPartitionAsync("keep-1");
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync(string partition, string path, byte[] payload)
    {
        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync(
            path, payload, request => request.Headers.Add("X-Psps-Partition", partition), Ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Drain_waits_and_says_what_it_moved()
    {
        await SeedAsync("drain-wait", "/vol/d1.bin", TestData.RandomBytes(2048, seed: 81));
        await SeedAsync("drain-wait", "/vol/d2.bin", TestData.RandomBytes(4096, seed: 82));

        var run = await _cli.RunAsync(Ct, "partition", "drain", "drain-wait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().Be("drained drain-wait (2 blobs, 6144 bytes)");
    }

    [Fact]
    public async Task No_wait_prints_the_job_id_and_returns_at_once()
    {
        await SeedAsync("drain-nowait", "/vol/d3.bin", TestData.RandomBytes(1024, seed: 83));

        var run = await _cli.RunAsync(Ct, "partition", "drain", "drain-nowait", "--no-wait");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().StartWith("job j_");
        run.Out.Should().NotContain("drained");

        var watched = await _cli.RunAsync(Ct, "jobs", "watch", run.Out.Trim()["job ".Length..]);
        watched.Exit.Should().Be(ExitCodes.Ok, watched.Err);
    }

    /// <summary><c>set-state draining</c> is accepted now (it used to be rejected by the CLI itself) and says
    /// which job it started, because nothing else would tell the user the PATCH did any work.</summary>
    [Fact]
    public async Task Set_state_draining_is_accepted_and_names_the_job_it_started()
    {
        var run = await _cli.RunAsync(Ct, "partition", "set-state", "drain-state", "draining");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("drain-state").And.Contain("draining").And.Contain("job j_");

        var back = await _cli.RunAsync(Ct, "partition", "set-state", "drain-state", "active");
        back.Exit.Should().Be(ExitCodes.Ok, back.Err);
    }

    [Fact]
    public async Task Remove_refuses_before_the_drain_and_succeeds_after_it()
    {
        await SeedAsync("drain-remove", "/vol/d4.bin", TestData.RandomBytes(3000, seed: 84));

        var refused = await _cli.RunAsync(Ct, "partition", "remove", "drain-remove");
        refused.Exit.Should().NotBe(ExitCodes.Ok);
        refused.Err.Should().Contain("drain-remove").And.Contain("draining");

        var drained = await _cli.RunAsync(Ct, "partition", "drain", "drain-remove");
        drained.Exit.Should().Be(ExitCodes.Ok, drained.Err);

        var removed = await _cli.RunAsync(Ct, "partition", "remove", "drain-remove");
        removed.Exit.Should().Be(ExitCodes.Ok, removed.Err);
        removed.Out.Should().Contain("removed partition 'drain-remove'");
    }
}
