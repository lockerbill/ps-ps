using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps rebalance plan [--mode rules|even] [--dry-run]</c> and <c>psps rebalance apply
/// &lt;planId&gt;</c> (FS §9, §17): the plan prints as a table an operator can read before committing to it,
/// and the apply waits for the job and reports what actually moved.</summary>
public sealed class RebalanceCommandsTests : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;

    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.PartitionCapacityBytes = 16 * MiB;
            options.ExtraConfig["Placement:DefaultHeadroomBytes"] = "0";
        });
        await _factory.AddLocalFsPartitionAsync("local-2", 16 * MiB);
        _cli = new CliRunner(_factory);

        using var client = _factory.CreateClient();
        for (var i = 0; i < 6; i++)
        {
            using var response = await client.PutContentAsync(
                $"/vol/r{i}.bin",
                TestData.RandomBytes((int)MiB, seed: 900 + i),
                request => request.Headers.Add("X-Psps-Partition", "local-1"),
                TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
        }
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Plan_prints_the_moves_the_plan_id_and_the_estimate()
    {
        var run = await _cli.RunAsync(Ct, "rebalance", "plan", "--mode", "even");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("BLOB").And.Contain("FROM").And.Contain("TO").And.Contain("SIZE");
        run.Out.Should().Contain("plan rp_");
        run.Out.Should().Contain("estimated");
        run.Out.Should().Contain("b_", "every row names the blob that moves");
    }

    [Fact]
    public async Task A_dry_run_prints_the_same_table_without_a_plan_id()
    {
        var run = await _cli.RunAsync(Ct, "rebalance", "plan", "--mode", "even", "--dry-run");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain("BLOB").And.Contain("estimated");
        run.Out.Should().NotContain("rp_", "a dry run is never stored, so there is no id to apply");
    }

    [Fact]
    public async Task Apply_waits_for_the_job_and_says_what_moved()
    {
        var planned = await _cli.RunAsync(Ct, "rebalance", "plan", "--mode", "even");
        planned.Exit.Should().Be(ExitCodes.Ok, planned.Err);

        var planId = planned.Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ').FirstOrDefault(word => word.StartsWith("rp_", StringComparison.Ordinal)))
            .First(id => id is not null)!;

        var run = await _cli.RunAsync(Ct, "rebalance", "apply", planId);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Trim().Should().MatchRegex(@"^moved \d+ \(\d+ bytes\), skipped 0$");
    }

    [Fact]
    public async Task An_unknown_plan_exits_non_zero()
    {
        var run = await _cli.RunAsync(Ct, "rebalance", "apply", "rp_nope");

        run.Exit.Should().NotBe(ExitCodes.Ok);
        run.Err.Should().Contain("rp_nope");
    }

    [Fact]
    public async Task An_unknown_mode_is_refused_before_anything_is_planned()
    {
        var run = await _cli.RunAsync(Ct, "rebalance", "plan", "--mode", "sideways");

        run.Exit.Should().NotBe(ExitCodes.Ok);
        run.Err.Should().Contain("sideways");
    }
}
