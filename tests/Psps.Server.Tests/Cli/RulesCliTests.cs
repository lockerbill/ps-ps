using System.Net.Http.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Api.Json;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps rules list|export|import|edit|test</c> (task-4-brief.md; FS §5.3, §5.6, §17), driven
/// in-process through <see cref="Program.RunAsync"/> exactly like <see cref="CliTests"/>.</summary>
public sealed class RulesCliTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliHarness _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliHarness(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    /// <summary>The two-rule set every test in this file that needs stored rules starts from: a fully
    /// populated rule (every match field, a partition target and a tag target) and a catch-all default-shaped
    /// rule (empty match, no targets) — the pair FS §5.3's own example and the golden YAML below are built
    /// from.</summary>
    private static readonly object TwoRulesBody = new
    {
        rules = new object[]
        {
            new
            {
                name = "photos-to-drive",
                enabled = true,
                match = new
                {
                    pathPrefix = "/photos/",
                    pathGlob = "/photos/**/*.raw",
                    extensions = new[] { "jpg", "jpeg", "heic" },
                    minSize = 0,
                    maxSize = 5L * 1024 * 1024 * 1024,
                },
                targets = new object[] { new { partition = "local-1" }, new { tag = "archive" } },
                fallback = "most-free",
            },
            new
            {
                name = "catch-all",
                enabled = false,
                match = new { },
                targets = Array.Empty<object>(),
                fallback = "most-free",
            },
        },
    };

    private const string GoldenYaml =
        "- name: photos-to-drive\n" +
        "  enabled: true\n" +
        "  match:\n" +
        "    pathPrefix: /photos/\n" +
        "    pathGlob: \"/photos/**/*.raw\"\n" +
        "    extensions: [jpg, jpeg, heic]\n" +
        "    minSize: 0\n" +
        "    maxSize: 5GiB\n" +
        "  targets:\n" +
        "    - partition: local-1\n" +
        "    - tag: archive\n" +
        "  fallback: most-free\n" +
        "- name: catch-all\n" +
        "  enabled: false\n" +
        "  match: {}\n" +
        "  targets: []\n" +
        "  fallback: most-free\n";

    /// <summary>Adds a partition tagged <c>archive</c> so the golden set's <c>tag: archive</c> target (and any
    /// import of it) passes server-side validation.</summary>
    private async Task AddArchiveTaggedPartitionAsync()
    {
        var dir = Path.Combine(_factory.DataDir, "partitions", "archive-1");
        Directory.CreateDirectory(dir);

        using var raw = _factory.CreateClient();
        using var response = await raw.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "archive-1", provider = "localfs", config = new { path = dir }, tags = new[] { "archive" } },
            PspsJsonOptions.Web,
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task PutTwoRulesAsync()
    {
        using var raw = _factory.CreateClient();
        using var response = await raw.PutAsJsonAsync("/v1/rules", TwoRulesBody, PspsJsonOptions.Web, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Export_matches_the_fs_5_3_yaml_shape_exactly()
    {
        await AddArchiveTaggedPartitionAsync();
        await PutTwoRulesAsync();

        var result = await _cli.RunAsync("rules", "export");
        result.Exit.Should().Be(ExitCodes.Ok);
        Normalize(result.Out).Should().Be(GoldenYaml);
    }

    [Fact]
    public async Task Import_of_the_golden_yaml_round_trips_through_get_rules()
    {
        await AddArchiveTaggedPartitionAsync();

        var file = WriteTempYaml(GoldenYaml);
        try
        {
            var result = await _cli.RunAsync("rules", "import", file);
            result.Exit.Should().Be(ExitCodes.Ok);
            result.Out.Should().Contain("imported 2 rule(s).");

            using var raw = _factory.CreateClient();
            using var response = await raw.GetAsync("/v1/rules", TestContext.Current.CancellationToken);
            var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(PspsJsonOptions.Web, TestContext.Current.CancellationToken);
            var rules = json.GetProperty("rules");
            rules.GetArrayLength().Should().Be(2);
            rules[0].GetProperty("name").GetString().Should().Be("photos-to-drive");
            rules[0].GetProperty("match").GetProperty("maxSize").GetInt64().Should().Be(5L * 1024 * 1024 * 1024);
            rules[0].GetProperty("targets")[1].GetProperty("tag").GetString().Should().Be("archive");
            rules[1].GetProperty("name").GetString().Should().Be("catch-all");
            rules[1].GetProperty("enabled").GetBoolean().Should().BeFalse();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Test_command_names_the_matched_rule_and_lists_candidates()
    {
        // A single, functionally coherent rule — unlike the golden two-rule set above (whose pathGlob/
        // extensions pair mirrors FS §5.3's own illustrative example, which no single real file satisfies both
        // halves of at once), this one actually matches the path used below.
        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos-rule",
                    enabled = true,
                    match = new { pathPrefix = "/photos/" },
                    targets = new object[] { new { partition = "local-1" } },
                    fallback = "most-free",
                },
            },
        };
        using (var raw = _factory.CreateClient())
        using (await raw.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, TestContext.Current.CancellationToken)) { }

        var result = await _cli.RunAsync("rules", "test", "ps:/photos/a.jpg", "--size", "1024");
        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("matched rule: photos-rule");
        result.Out.Should().Contain("local-1");
    }

    [Fact]
    public async Task List_shows_the_stored_rules()
    {
        await AddArchiveTaggedPartitionAsync();
        await PutTwoRulesAsync();

        var result = await _cli.RunAsync("rules", "list");
        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("photos-to-drive");
        result.Out.Should().Contain("catch-all");
    }

    [Fact]
    public async Task Edit_with_a_fake_launcher_writing_valid_yaml_imports_it()
    {
        const string edited =
            "- name: edited-rule\n" +
            "  enabled: true\n" +
            "  match: {}\n" +
            "  targets: []\n" +
            "  fallback: most-free\n";

        _cli.EditorLauncher = tempFile =>
        {
            File.WriteAllText(tempFile, edited);
            return Task.FromResult(0);
        };

        var result = await _cli.RunAsync("rules", "edit");
        result.Exit.Should().Be(ExitCodes.Ok);
        result.Out.Should().Contain("imported 1 rule(s).");

        using var raw = _factory.CreateClient();
        using var response = await raw.GetAsync("/v1/rules", TestContext.Current.CancellationToken);
        var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(PspsJsonOptions.Web, TestContext.Current.CancellationToken);
        json.GetProperty("rules")[0].GetProperty("name").GetString().Should().Be("edited-rule");
    }

    [Fact]
    public async Task Edit_with_malformed_yaml_noninteractive_exits_2_with_problems_printed()
    {
        // A mapping, not the required top-level sequence of rules: RulesYaml.Parse rejects it locally before
        // anything is even sent to the server — exercises the "invalid YAML" half of task-4-brief.md's edit
        // test, distinct from a syntactically valid but semantically rejected (RuleValidation) edit below.
        const string broken = "name: not-a-sequence\n";

        _cli.EditorLauncher = tempFile =>
        {
            File.WriteAllText(tempFile, broken);
            return Task.FromResult(0);
        };

        var result = await _cli.RunAsync("rules", "edit");
        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("sequence");
    }

    [Fact]
    public async Task Edit_interactive_with_eof_on_the_reedit_prompt_stops_after_one_launch()
    {
        // Fix round 1 ruling: EOF on the "Edit again?" prompt (In.ReadLineAsync returns null, the same thing
        // a closed/empty stdin stream produces) must stop, not loop forever treating EOF as "yes". Interactive
        // has to be true here — that prompt is only reached when it is.
        const string broken = "name: not-a-sequence\n";
        var launchCount = 0;

        _cli.IsInteractive = true;
        _cli.In = new StringReader(""); // ReadLineAsync() on an empty reader returns null (EOF) immediately.
        _cli.EditorLauncher = tempFile =>
        {
            launchCount++;
            File.WriteAllText(tempFile, broken);
            return Task.FromResult(0);
        };

        var result = await _cli.RunAsync("rules", "edit");
        result.Exit.Should().Be(ExitCodes.Usage);
        launchCount.Should().Be(1);
    }

    [Fact]
    public async Task Edit_with_a_server_rejected_rule_noninteractive_exits_2_with_problems_printed()
    {
        // Syntactically valid YAML naming a partition that does not exist — accepted locally, rejected by the
        // server's RuleValidation, whose `details.problems` must reach Err.
        const string invalid =
            "- name: bad\n" +
            "  enabled: true\n" +
            "  match: {}\n" +
            "  targets:\n" +
            "    - partition: does-not-exist\n" +
            "  fallback: most-free\n";

        _cli.EditorLauncher = tempFile =>
        {
            File.WriteAllText(tempFile, invalid);
            return Task.FromResult(0);
        };

        var result = await _cli.RunAsync("rules", "edit");
        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("does-not-exist");
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string WriteTempYaml(string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "psps-tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "rules-cli-" + Ulid.NewString() + ".yaml");
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Mirrors <see cref="CliTests"/>'s own nested harness, plus <see cref="EditorLauncher"/> and
    /// <see cref="In"/> for <c>rules edit</c> (not needed by any other command family).</summary>
    private sealed class CliHarness(PspsFactory factory)
    {
        private readonly string _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "rules-cli-profiles-" + Ulid.NewString() + ".toml");

        public Func<string, Task<int>>? EditorLauncher { get; set; }

        public TextReader In { get; set; } = TextReader.Null;

        /// <summary>False by default, matching every non-edit command family's tests; a <c>rules edit</c> test
        /// exercising the "Edit again?" prompt (and so <see cref="In"/>) must opt into true.</summary>
        public bool IsInteractive { get; set; }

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
                IsInteractive,
                () => stdout,
                In,
                EditorLauncher);

            var fullArgs = new[] { "--server", "http://test" }.Concat(args).ToArray();
            var exit = await Program.RunAsync(fullArgs, env).ConfigureAwait(false);
            return new CliResult(exit, outWriter.ToString(), errWriter.ToString());
        }
    }

    private sealed record CliResult(int Exit, string Out, string Err);
}
