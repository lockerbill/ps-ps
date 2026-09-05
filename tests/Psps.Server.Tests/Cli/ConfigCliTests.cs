using System.Net.Http.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps config get|set</c> and <c>psps partition set-state|tag|set|health|show</c> (task-5-brief.md;
/// FS §17), driven in-process through <see cref="Program.RunAsync"/> exactly like <see cref="CliTests"/>.</summary>
public sealed class ConfigCliTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliHarness _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliHarness(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Config_get_prints_a_table_of_key_value_source()
    {
        var result = await _cli.RunAsync("config", "get");

        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("KEY").And.Contain("SOURCE");
        result.Out.Should().Contain("trash.retention").And.Contain("30.00:00:00").And.Contain("default");
        result.Out.Should().Contain("dedup.mode");
    }

    [Fact]
    public async Task Config_get_with_a_key_prints_only_that_key()
    {
        var result = await _cli.RunAsync("config", "get", "trash.retention");

        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("trash.retention");
        result.Out.Should().NotContain("dedup.mode");
    }

    [Fact]
    public async Task Config_get_with_an_unknown_key_is_a_usage_error()
    {
        var result = await _cli.RunAsync("config", "get", "nope");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("unknown setting");
    }

    [Fact]
    public async Task Config_set_stores_an_override_and_reports_the_new_value()
    {
        var set = await _cli.RunAsync("config", "set", "trash.retention", "P7D");

        set.Exit.Should().Be(ExitCodes.Ok);
        set.Out.Should().Contain("7.00:00:00").And.Contain("setting");

        var get = await _cli.RunAsync("config", "get", "trash.retention");
        get.Out.Should().Contain("7.00:00:00").And.Contain("setting");
    }

    [Fact]
    public async Task Config_set_accepts_an_iec_size()
    {
        var set = await _cli.RunAsync("config", "set", "upload.partBufferBytes", "512MiB");

        set.Exit.Should().Be(ExitCodes.Ok);
        set.Out.Should().Contain("536870912");
    }

    [Fact]
    public async Task Config_set_unset_restores_the_default()
    {
        (await _cli.RunAsync("config", "set", "trash.retention", "P7D")).Exit.Should().Be(ExitCodes.Ok);

        var unset = await _cli.RunAsync("config", "set", "trash.retention", "--unset");

        unset.Exit.Should().Be(ExitCodes.Ok);
        unset.Out.Should().Contain("30.00:00:00").And.Contain("default");
    }

    [Fact]
    public async Task Config_set_with_a_bad_value_reports_the_server_problem()
    {
        var result = await _cli.RunAsync("config", "set", "jobs.maxConcurrent", "0");

        result.Exit.Should().NotBe(ExitCodes.Ok);
        result.Err.Should().Contain("jobs.maxConcurrent");
    }

    [Fact]
    public async Task Config_set_without_a_value_is_a_usage_error()
    {
        var result = await _cli.RunAsync("config", "set", "trash.retention");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("value is required");
    }

    [Fact]
    public async Task Partition_set_state_changes_the_state()
    {
        var result = await _cli.RunAsync("partition", "set-state", "local-1", "readonly");

        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("readonly");

        var show = await _cli.RunAsync("partition", "show", "local-1");
        show.Out.Should().Contain("state: readonly");
    }

    [Fact]
    public async Task Partition_set_state_refuses_a_state_the_user_may_not_set()
    {
        var result = await _cli.RunAsync("partition", "set-state", "local-1", "unreachable");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("invalid state");
    }

    [Fact]
    public async Task Partition_tag_adds_and_removes_tags()
    {
        (await _cli.RunAsync("partition", "tag", "local-1", "--add", "fast", "--add", "ssd")).Exit.Should().Be(ExitCodes.Ok);

        var removed = await _cli.RunAsync("partition", "tag", "local-1", "--remove", "fast", "--add", "cheap");

        removed.Exit.Should().Be(ExitCodes.Ok);
        removed.Out.Should().Contain("ssd").And.Contain("cheap").And.NotContain("fast");

        var show = await _cli.RunAsync("partition", "show", "local-1");
        show.Out.Should().Contain("tags: ssd,cheap");
    }

    [Fact]
    public async Task Partition_tag_without_add_or_remove_is_a_usage_error()
    {
        var result = await _cli.RunAsync("partition", "tag", "local-1");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("--add");
    }

    [Fact]
    public async Task Partition_set_updates_priority_headroom_and_capacity_override()
    {
        var result = await _cli.RunAsync(
            "partition", "set", "local-1",
            "--priority", "5",
            "--headroom-bytes", "8MiB",
            "--headroom-percent", "1",
            "--capacity", "1GiB");

        result.Exit.Should().Be(ExitCodes.Ok);

        var show = await _cli.RunAsync("partition", "show", "local-1");
        show.Out.Should().Contain("priority: 5");
        show.Out.Should().Contain("headroomBytes: 8388608");
        show.Out.Should().Contain("capacityOverride: 1073741824");
    }

    [Fact]
    public async Task Partition_set_capacity_none_clears_the_override()
    {
        (await _cli.RunAsync("partition", "set", "local-1", "--capacity", "1GiB")).Exit.Should().Be(ExitCodes.Ok);

        var cleared = await _cli.RunAsync("partition", "set", "local-1", "--capacity", "none");

        cleared.Exit.Should().Be(ExitCodes.Ok);
        (await _cli.RunAsync("partition", "show", "local-1")).Out.Should().Contain("capacityOverride: -");
    }

    [Fact]
    public async Task Partition_set_without_any_option_is_a_usage_error()
    {
        var result = await _cli.RunAsync("partition", "set", "local-1");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("at least one");
    }

    [Fact]
    public async Task Partition_health_runs_a_check_now()
    {
        var result = await _cli.RunAsync("partition", "health", "local-1");

        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("health: ok");
    }

    /// <summary>Mirrors <see cref="CliTests"/>'s own nested harness; no editor or stdin is needed here.</summary>
    private sealed class CliHarness(PspsFactory factory)
    {
        private readonly string _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "config-cli-profiles-" + Ulid.NewString() + ".toml");

        public async Task<CliResult> RunAsync(params string[] args)
        {
            var outWriter = new StringWriter();
            var errWriter = new StringWriter();
            var stdout = new MemoryStream();

            var env = new CliEnvironment(
                outWriter,
                errWriter,
                (_, key) => factory.CreateClient(key),
                _profilesPath,
                _profilesPath + ".uploads.json",
                new Dictionary<string, string?>(StringComparer.Ordinal),
                IsInteractive: false,
                () => stdout,
                TextReader.Null);

            var fullArgs = new[] { "--server", "http://test" }.Concat(args).ToArray();
            var exit = await Program.RunAsync(fullArgs, env).ConfigureAwait(false);
            return new CliResult(exit, outWriter.ToString(), errWriter.ToString());
        }
    }

    private sealed record CliResult(int Exit, string Out, string Err);
}
