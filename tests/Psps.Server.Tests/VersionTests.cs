using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using FluentAssertions;

namespace Psps.Server.Tests;

/// <summary>M11.8 (task-8-brief.md, its pinned review-focus item "Release version"): the release workflow
/// builds a tagged commit with <c>-p:Version=&lt;tag&gt;</c>, and both the CLI's own <c>--version</c> and the
/// server's <c>GET /v1/status</c> must report that tag's version — never the <c>0.1.0</c> default
/// <c>Directory.Build.props</c> carries for every other build, and never with a stray suffix either. Two
/// of the facts below pin both ends (the third, <see cref="A_single_file_publish_embeds_every_pdb"/>, is M12.8's):
///
/// <para><see cref="The_informational_version_is_overridable_at_build_time"/> is the slow one: it shells out
/// to a real <c>dotnet publish</c> of <c>src/Psps.Cli</c> with an overridden <c>Version</c> and
/// <c>IncludeSourceRevisionInInformationalVersion=false</c>, and runs the result. <c>[Trait("Category","Release")]</c> keeps it out of the normal gate (CLAUDE.md's command list) and CI's main test step; the
/// release workflow and Task 11 run it. The CLI matrix (<c>release.yml</c>) and <c>deploy/Dockerfile</c> pass
/// the same property, on the same reasoning: a build taken inside a git checkout gets the .NET SDK's own
/// <c>+&lt;sourcerevisionid&gt;</c> suffix on <c>AssemblyInformationalVersion</c> by default (confirmed
/// empirically: even <c>-p:InformationalVersion=0.0.1-local</c> alone still comes back suffixed) — that
/// suffix is a build diagnostic, not part of the version a tag names, so every release-shaped publish turns
/// it off outright rather than leaving a caller to strip it.</para>
///
/// <para><see cref="Status_reports_the_assemblys_informational_version"/> is fast and in-process: it asserts
/// <c>/v1/status</c>'s <c>version</c> against THIS test run's own assembly attribute, off
/// <see cref="StatusEndpoints"/> directly — the same reflection call the endpoint makes — so it runs in every
/// normal test pass and catches a regression in that mapping without needing a subprocess at all. THIS
/// build (an ordinary <c>dotnet build</c>/<c>dotnet test</c>, not a release-shaped publish) still gets the
/// SDK's suffix, which is exactly why <c>StatusEndpoints.GetVersion()</c> still strips it: a plain
/// <c>dotnet run --project src/Psps.Cli -- serve</c> in a working checkout — an ordinary local-dev path, not
/// a tagged release — would otherwise leak that suffix into <c>/v1/status</c>. This fact strips the same way
/// on the expected side, so it stays green for both cases.</para></summary>
public sealed class VersionTests
{
    private const string OverrideVersion = "9.8.7";

    [Trait("Category", "Release")]
    [Fact]
    public async Task The_informational_version_is_overridable_at_build_time()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = RepoRoot();
        var outDir = Path.Combine(Path.GetTempPath(), "psps-tests", "version-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);

        try
        {
            // Only Version is overridden — the release workflow's build-arg does the same (task-8-brief.md
            // step 4: `build-args: VERSION=${tag#v}`, which flows to `-p:Version=` alone in the Dockerfile).
            // InformationalVersion must pick it up on its own, via Directory.Build.props's default.
            // IncludeSourceRevisionInInformationalVersion=false (fix round 1, fold-in a) turns off the SDK's
            // own +<sha> suffix for this release-shaped publish, so the assertion below can be an exact
            // match — no stripping needed, unlike Status_reports_the_assemblys_informational_version below,
            // which exercises an ordinary (non-release) build and still needs it.
            var publish = await RunAsync(
                "dotnet",
                [
                    "publish", "src/Psps.Cli/Psps.Cli.csproj",
                    "-c", "Release",
                    "-o", outDir,
                    $"-p:Version={OverrideVersion}",
                    "-p:IncludeSourceRevisionInInformationalVersion=false",
                ],
                repoRoot,
                ct);

            // M12.8: a failed publish used to surface only as "psps.dll not found" two steps later.
            publish.ExitCode.Should().Be(0, $"'dotnet publish' must succeed; stdout:\n{publish.Stdout}\nstderr:\n{publish.Stderr}");

            var (exitCode, stdout, stderr) = await RunAsync(
                "dotnet",
                [Path.Combine(outDir, "psps.dll"), "--version"],
                outDir,
                ct);

            exitCode.Should().Be(0, $"'dotnet psps.dll --version' must succeed; stderr:\n{stderr}");
            stdout.Trim().Should().Be(OverrideVersion, "a release-shaped publish must report the exact tag version, with no +<sha> suffix");
        }
        finally
        {
            try
            {
                Directory.Delete(outDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Teardown tidiness only.
            }
        }
    }

    /// <summary>M12.8: a single-file publish (the release CLI binaries, ADR-0029) leaves exactly one
    /// executable — no <c>.pdb</c> beside it. <c>DebugType=embedded</c> lives in <c>Directory.Build.props</c>
    /// under the <c>PublishSingleFile</c> condition, so it applies to every project the CLI references: a
    /// <c>-p:</c> global property reaches them all, where the same line in <c>Psps.Cli.csproj</c> alone
    /// embedded only that project's own pdb and left every referenced project's beside the binary.</summary>
    [Trait("Category", "Release")]
    [Fact]
    public async Task A_single_file_publish_embeds_every_pdb()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = RepoRoot();
        var outDir = Path.Combine(Path.GetTempPath(), "psps-tests", "singlefile-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);

        try
        {
            var publish = await RunAsync(
                "dotnet",
                [
                    "publish", "src/Psps.Cli/Psps.Cli.csproj",
                    "-c", "Release",
                    "-r", RuntimeInformation.RuntimeIdentifier,
                    "-p:PublishSingleFile=true",
                    "-o", outDir,
                ],
                repoRoot,
                ct);

            publish.ExitCode.Should().Be(0, $"'dotnet publish' must succeed; stdout:\n{publish.Stdout}\nstderr:\n{publish.Stderr}");

            var executable = OperatingSystem.IsWindows() ? "psps.exe" : "psps";
            File.Exists(Path.Combine(outDir, executable)).Should().BeTrue($"a single-file publish must produce {executable}");
            Directory.GetFiles(outDir, "*.pdb", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Should().BeEmpty("every pdb must be embedded, not shipped beside the single-file binary");
        }
        finally
        {
            try
            {
                Directory.Delete(outDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Teardown tidiness only.
            }
        }
    }

    [Fact]
    public async Task Status_reports_the_assemblys_informational_version()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var factory = await PspsFactory.CreateAsync();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/v1/status", ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        var reported = json.GetProperty("version").GetString();

        var expected = StripBuildSuffix(
            typeof(Psps.Server.Api.Rest.StatusEndpoints).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(Psps.Server.Api.Rest.StatusEndpoints).Assembly.GetName().Version?.ToString()
                ?? "0.0.0");

        reported.Should().Be(expected);
    }

    /// <summary>The .NET SDK appends <c>+&lt;git-sha&gt;</c> to <c>AssemblyInformationalVersion</c> for a
    /// build taken inside a git checkout that has not turned the behaviour off — this test assembly's own
    /// ordinary build is exactly such a build, so <see cref="Status_reports_the_assemblys_informational_version"/> still needs this on its expected side. A release-shaped publish
    /// (<see cref="The_informational_version_is_overridable_at_build_time"/>, the CLI matrix, the Docker
    /// image) turns the suffix off at the source instead (<c>IncludeSourceRevisionInInformationalVersion=false</c>), so it has nothing to strip.</summary>
    private static string StripBuildSuffix(string version)
    {
        var plusIndex = version.IndexOf('+', StringComparison.Ordinal);
        return plusIndex < 0 ? version : version[..plusIndex];
    }

    /// <summary>Walks up from the test assembly's own output directory to the checkout root (identified by
    /// <c>psps.sln</c>), so the subprocess publish below runs against THIS checkout regardless of the
    /// current working directory the test runner started from.</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "psps.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find psps.sln above " + AppContext.BaseDirectory);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        return (process.ExitCode, stdout, stderr);
    }
}
