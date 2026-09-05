using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 2 (task-7-brief.md): a rule sends <c>/photos/**</c> to a small named partition
/// ("gdrive-bill" per the spec's own example — LocalFs here, like every other partition in this test suite,
/// since the real Google Drive adapter is a later milestone). <c>rules test</c> names the matched rule and
/// lists gdrive-bill first (it is the rule's explicit target, listed ahead of the most-free fallback
/// candidates regardless of free space); once gdrive-bill fills to its headroom, the next photo falls back to
/// whichever of the two other partitions the most-free ordering picks.</summary>
public sealed class Scenario2RulesTests : IAsyncLifetime
{
    private const long HeadroomBytes = 512 * 1024;
    private const double HeadroomPercent = 2;
    private const long PhotoSize = 1024 * 1024; // 1 MiB

    private PspsFactory _factory = null!;
    private string _profilesPath = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.CreateDefaultPartition = false);
        _profilesPath = Path.Combine(Path.GetTempPath(), "psps-tests", "scenario2-profiles-" + Ulid.NewString() + ".toml");

        using var client = _factory.CreateClient();
        foreach (var (name, capacity) in new (string Name, long Capacity)[]
                 {
                     ("gdrive-bill", 8L * 1024 * 1024),
                     ("local-2", 64L * 1024 * 1024),
                     ("local-3", 64L * 1024 * 1024),
                 })
        {
            await _factory.AddLocalFsPartitionAsync(name, capacity);

            // Every partition gets the same small headroom, not just gdrive-bill: the server default
            // (Placement:DefaultHeadroomBytes = 512 MiB) would swallow local-2/local-3's entire 64 MiB
            // capacity, making them permanently unusable as a fallback target and the "next photo upload
            // falls back to most-free" half of the scenario untestable.
            using var patch = await client.PatchAsJsonAsync(
                $"/v1/partitions/{name}",
                new { headroomBytes = HeadroomBytes, headroomPercent = HeadroomPercent },
                PspsJsonOptions.Web,
                TestContext.Current.CancellationToken);
            patch.EnsureSuccessStatusCode();
        }

        var rulesBody = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos-to-drive",
                    enabled = true,
                    match = new { pathGlob = "/photos/**" },
                    targets = new object[] { new { partition = "gdrive-bill" } },
                    fallback = "most-free",
                },
            },
        };
        using var putRules = await client.PutAsJsonAsync("/v1/rules", rulesBody, PspsJsonOptions.Web, TestContext.Current.CancellationToken);
        putRules.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Photos_land_on_gdrive_bill_until_full_then_fall_back_to_most_free()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (var upload = await client.PutContentAsync("/photos/a.jpg", TestData.RandomBytes((int)PhotoSize), ct: ct))
        {
            upload.StatusCode.Should().Be(HttpStatusCode.Created);
            upload.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("gdrive-bill");
        }

        var cliResult = await RunCliAsync("rules", "test", "ps:/photos/a.jpg", "--size", PhotoSize.ToString());
        cliResult.Exit.Should().Be(ExitCodes.Ok, $"stderr: {cliResult.Err}");
        cliResult.Out.Should().Contain("photos-to-drive");

        var candidateLines = cliResult.Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .SkipWhile(line => !line.StartsWith("NAME", StringComparison.Ordinal))
            .Skip(1)
            .ToList();
        candidateLines.Should().NotBeEmpty();
        candidateLines[0].Should().StartWith("gdrive-bill", "gdrive-bill is the rule's explicit target, so it must be listed ahead of the most-free fallback candidates regardless of free space");

        // Fill gdrive-bill up to its headroom with more 1 MiB photos. /v1/rules/evaluate reserves nothing, so
        // it can be polled before each upload to find the exact point at which gdrive-bill would be rejected —
        // an ordinary PUT past that point would just silently fall back rather than telling us where the line
        // is.
        var fillIndex = 0;
        const int maxFillUploads = 20;
        while (fillIndex < maxFillUploads)
        {
            using var evaluate = await client.GetAsync(
                $"/v1/rules/evaluate?path={Uri.EscapeDataString($"/photos/probe{fillIndex}.jpg")}&size={PhotoSize}",
                ct);
            evaluate.StatusCode.Should().Be(HttpStatusCode.OK);
            var evalJson = await evaluate.JsonAsync(ct);
            var gdriveBillIsFull = evalJson.GetProperty("rejected").EnumerateArray().Any(rejected =>
            {
                var reason = rejected.GetProperty("reason").GetString() ?? "";
                return rejected.GetProperty("partition").GetProperty("name").GetString() == "gdrive-bill"
                    && reason.Contains("free", StringComparison.Ordinal)
                    && reason.Contains('<');
            });

            if (gdriveBillIsFull)
            {
                break;
            }

            fillIndex++;
            using var fill = await client.PutContentAsync(
                $"/photos/fill{fillIndex}.jpg",
                TestData.RandomBytes((int)PhotoSize, seed: 30_000_000 + fillIndex),
                ct: ct);
            fill.StatusCode.Should().Be(HttpStatusCode.Created);
            fill.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be(
                "gdrive-bill",
                "evaluate said a moment ago that gdrive-bill still had room for this upload");
        }

        fillIndex.Should().BeLessThan(maxFillUploads, "gdrive-bill (8 MiB capacity, 1 MiB photos) must fill within a handful of uploads");

        using var overflow = await client.PutContentAsync("/photos/overflow.jpg", TestData.RandomBytes((int)PhotoSize, seed: 987_654), ct: ct);
        overflow.StatusCode.Should().Be(HttpStatusCode.Created);
        var overflowPartition = overflow.Headers.GetValues("X-Psps-Partition").Single();
        overflowPartition.Should().NotBe("gdrive-bill", "gdrive-bill is now full, so this upload must fall back to the most-free candidate");
        overflowPartition.Should().BeOneOf("local-2", "local-3");

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/photos/overflow.jpg"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
        var statJson = await stat.JsonAsync(ct);
        statJson.GetProperty("partition").GetProperty("name").GetString().Should().Be(overflowPartition);
    }

    /// <summary>Drives <see cref="Program.RunAsync"/> in-process against <see cref="_factory"/>, mirroring
    /// <c>CliTests.CliHarness</c> / <c>ThousandFilesTests.RunCliAsync</c> (task-7-brief.md).</summary>
    private async Task<CliResult> RunCliAsync(params string[] args)
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var stdout = new MemoryStream();

        var env = new CliEnvironment(
            outWriter,
            errWriter,
            (_, key) => _factory.CreateClient(key),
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

    private sealed record CliResult(int Exit, string Out, string Err);
}
