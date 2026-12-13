using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using FluentAssertions;

namespace Psps.S3Conformance;

/// <summary>The external tools FS §14.4 names as the conformance bar and this suite drives.</summary>
public enum ConformanceTool
{
    /// <summary>`rclone` — the <c>rclone/rclone</c> image, whose entrypoint is already <c>rclone</c>.</summary>
    Rclone,

    /// <summary>`aws` (CLI v2) — the <c>amazon/aws-cli</c> image, whose entrypoint is already <c>aws</c>.</summary>
    AwsCli,
}

/// <summary>What one tool invocation produced. <see cref="Output"/> is what an assertion message should
/// carry: the tools split their reporting between the two streams inconsistently (rclone writes its whole
/// log to stderr, aws-cli its progress to stdout), so a failure is only readable with both.</summary>
public sealed record ToolResult(int ExitCode, string Stdout, string Stderr)
{
    public string Output => string.Concat(Stdout, Stderr);
}

/// <summary>The one assertion every conformance step starts with. A failing external tool is only
/// diagnosable from what it printed, so the whole output goes into the failure message.</summary>
public static class ToolResultExtensions
{
    public static ToolResult ShouldSucceed(this ToolResult result, string because)
    {
        ArgumentNullException.ThrowIfNull(result);
        result.ExitCode.Should().Be(0, "{0}, but the tool said: {1}", because, result.Output);
        return result;
    }
}

/// <summary>Runs one external tool against the server under test. Two implementations exist because the two
/// environments this suite meets are different: a developer machine or CI runner with the binary installed
/// (<see cref="LocalBinaryRunner"/>) and one with only Docker (<see cref="DockerRunner"/>).
///
/// <para>Arguments are written against the container's view of the world — the shared directory is always
/// <c>/data</c> — and <see cref="LocalBinaryRunner"/> rewrites that prefix to the host directory, so a test
/// reads the same either way.</para></summary>
public interface IToolRunner
{
    /// <summary>How this runner executed the tool, for the run report ("local binary …" / "docker …").</summary>
    string Description { get; }

    /// <summary>The S3 endpoint URL the tool must be pointed at: the loopback address for a local binary,
    /// <c>host.docker.internal</c> for a container.</summary>
    string Endpoint { get; }

    /// <summary>The time zone the tool formats timestamps in — <c>rclone lsl</c> prints modification times
    /// in local time. Containers are pinned to UTC with <c>TZ</c>; a local binary uses the machine's zone.</summary>
    TimeZoneInfo DisplayTimeZone { get; }

    Task<ToolResult> RunAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default);
}

/// <summary>The shared directory's two names: <c>/data</c> inside a container, the fixture's work directory
/// on the host.</summary>
internal static class DataPaths
{
    public const string Mount = "/data";

    public static string ToHost(string argument, string workDir)
    {
        if (string.Equals(argument, Mount, StringComparison.Ordinal))
        {
            return workDir;
        }

        if (!argument.StartsWith(Mount + "/", StringComparison.Ordinal))
        {
            return argument;
        }

        var relative = argument[(Mount.Length + 1)..].Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(workDir, relative);
    }
}

/// <summary>Locating the tools.</summary>
public static class ToolRunners
{
    public static string ExecutableName(ConformanceTool tool) => tool switch
    {
        ConformanceTool.Rclone => "rclone",
        ConformanceTool.AwsCli => "aws",
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    public static string Image(ConformanceTool tool) => tool switch
    {
        ConformanceTool.Rclone => "rclone/rclone:latest",
        ConformanceTool.AwsCli => "amazon/aws-cli:latest",
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };

    /// <summary>The full path of <paramref name="executable"/> on <c>PATH</c>, or null. Written by hand
    /// rather than shelling out to <c>where</c>/<c>which</c> so that a machine without either still gets a
    /// straight answer.</summary>
    public static string? FindOnPath(string executable)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string[] extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(directory.Trim('"'), executable + extension);
                }
                catch (ArgumentException)
                {
                    // A PATH entry with an invalid character: skip it rather than fail the whole probe.
                    continue;
                }

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

/// <summary>Runs the tool as a child process of the test run, from an installed binary.</summary>
public sealed class LocalBinaryRunner(string executablePath, string workDir, string endpoint) : IToolRunner
{
    public string Description => $"local binary {executablePath}";

    public string Endpoint => endpoint;

    public TimeZoneInfo DisplayTimeZone => TimeZoneInfo.Local;

    public async Task<ToolResult> RunAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(DataPaths.ToHost(argument, workDir));
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{executablePath}'.");

        // Both streams are drained concurrently with the wait: a tool that fills one pipe's buffer while we
        // block on the other would deadlock.
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return new ToolResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}

/// <summary>Runs the tool as a one-shot container, with the fixture's work directory bind-mounted at
/// <c>/data</c> and the host reachable as <c>host.docker.internal</c>.
///
/// <para>The container is on the default bridge network and its image's own entrypoint (<c>rclone</c> /
/// <c>aws</c>) is left alone, so the arguments a test writes are exactly the arguments a user would type.
/// <c>WithExtraHost</c> is what makes <c>host.docker.internal</c> resolve on a plain Linux daemon; Docker
/// Desktop already provides the name and the extra entry is harmless there.</para></summary>
public sealed class DockerRunner(string image, string workDir, string endpoint) : IToolRunner
{
    public string Description => $"docker {image}";

    public string Endpoint => endpoint;

    public TimeZoneInfo DisplayTimeZone => TimeZoneInfo.Utc;

    public async Task<ToolResult> RunAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var builder = new ContainerBuilder(image)
            .WithBindMount(workDir, DataPaths.Mount)
            .WithExtraHost(ConformanceFixture.ContainerHost, "host-gateway")
            .WithEnvironment("TZ", "UTC")
            .WithCommand([.. arguments])
            .WithWaitStrategy(Wait.ForUnixContainer().AddCustomWaitStrategy(new RunsToCompletion()));

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                builder = builder.WithEnvironment(key, value);
            }
        }

        var container = builder.Build();
        try
        {
            try
            {
                await container.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ContainerNotRunningException)
            {
                // Expected, and racy: a one-shot command often finishes before StartAsync's own readiness
                // check looks at the container, and Testcontainers reports that as "exited unexpectedly".
                // For us it is the normal outcome — the exit code and the logs are still there.
            }

            var exitCode = await container.GetExitCodeAsync(cancellationToken).ConfigureAwait(false);
            var (stdout, stderr) = await container
                .GetLogsAsync(default, default, timestampsEnabled: false, cancellationToken)
                .ConfigureAwait(false);
            return new ToolResult((int)exitCode, stdout, stderr);
        }
        finally
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A wait strategy that is satisfied immediately. The containers here are one-shot commands
    /// that may well have exited before <c>StartAsync</c> returns, so waiting for a *running* container is
    /// the wrong condition; the real wait is <see cref="IContainer.GetExitCodeAsync"/>, which blocks on the
    /// daemon until the container exits and then hands back its status.</summary>
    private sealed class RunsToCompletion : IWaitUntil
    {
        public Task<bool> UntilAsync(IContainer container) => Task.FromResult(true);
    }
}
