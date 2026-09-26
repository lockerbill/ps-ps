using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;

namespace Psps.Server.Tests;

/// <summary>M11.8 (task-8-brief.md, its pinned review-focus item "Release version"): the release workflow
/// builds a tagged commit with <c>-p:Version=&lt;tag&gt;</c>, and both the CLI's own <c>--version</c> and the
/// server's <c>GET /v1/status</c> must report that tag's version — never the <c>0.1.0</c> default
/// <c>Directory.Build.props</c> carries for every other build. The two facts below pin both ends:
///
/// <para><see cref="The_informational_version_is_overridable_at_build_time"/> is the slow one: it shells out
/// to a real <c>dotnet publish</c> of <c>src/Psps.Cli</c> with an overridden <c>Version</c> only, and runs
/// the result. <c>[Trait("Category","Release")]</c> keeps it out of the normal gate (CLAUDE.md's command
/// list) and CI's main test step; the release workflow and Task 11 run it.</para>
///
/// <para><see cref="Status_reports_the_assemblys_informational_version"/> is fast and in-process: it asserts
/// <c>/v1/status</c>'s <c>version</c> against THIS test run's own assembly attribute, off
/// <see cref="StatusEndpoints"/> directly — the same reflection call the endpoint makes — so it runs in every
/// normal test pass and catches a regression in that mapping without needing a subprocess at all.</para>
///
/// <para>Both strip the <c>+&lt;sourcerevisionid&gt;</c> suffix the .NET SDK appends to
/// <c>AssemblyInformationalVersion</c> for a build inside a git checkout (confirmed empirically: even
/// <c>-p:InformationalVersion=0.0.1-local</c> comes back as <c>0.0.1-local+&lt;40-hex-sha&gt;</c>) — that
/// suffix is not part of the version a tag names.</para></summary>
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
            await RunAsync(
                "dotnet",
                [
                    "publish", "src/Psps.Cli/Psps.Cli.csproj",
                    "-c", "Release",
                    "-o", outDir,
                    $"-p:Version={OverrideVersion}",
                ],
                repoRoot,
                ct);

            var (exitCode, stdout, stderr) = await RunAsync(
                "dotnet",
                [Path.Combine(outDir, "psps.dll"), "--version"],
                outDir,
                ct);

            exitCode.Should().Be(0, $"'dotnet psps.dll --version' must succeed; stderr:\n{stderr}");
            StripBuildSuffix(stdout.Trim()).Should().Be(OverrideVersion);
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

    /// <summary>The .NET SDK appends <c>+&lt;git-sha&gt;</c> to <c>AssemblyInformationalVersion</c> for any
    /// build taken inside a git checkout, even when <c>InformationalVersion</c> is set explicitly — verified
    /// empirically against this repo's own build output. Neither <c>psps --version</c> nor <c>/v1/status</c>
    /// is expected to carry it; both facts compare against the version proper only.</summary>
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
