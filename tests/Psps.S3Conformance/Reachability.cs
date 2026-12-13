using System.Collections.Concurrent;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Psps.S3Conformance;

/// <summary>Answers the one question every container-backed test depends on: can a container reach the
/// server running in this process? Two things can say no — Docker is not there at all, or the host firewall
/// drops the Docker vNIC's traffic to the loopback listener — and neither is a ps-ps defect, so the tests
/// skip with the reason rather than failing. Under <c>PSPS_REQUIRE_DOCKER=1</c> (CI) they fail instead.
///
/// <para>The probe runs at most once per port per test run: it costs a container start, and its answer
/// cannot change while the fixture's listener stays up.</para></summary>
internal static class Reachability
{
    /// <summary>Already on this machine and tiny; the probe asserts nothing about the image itself, so it is
    /// not worth pinning a tag that every CI run would have to pull.</summary>
    private const string ProbeImage = "alpine:latest";

    private static readonly ConcurrentDictionary<int, Task<Result>> Probes = new();

    public sealed record Result(bool Ok, string Reason);

    public static Task<Result> ProbeAsync(int port) => Probes.GetOrAdd(port, ProbeCoreAsync);

    private static async Task<Result> ProbeCoreAsync(int port)
    {
        var url = $"http://{ConformanceFixture.ContainerHost}:{port}/healthz";

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        IContainer? container = null;
        try
        {
            container = new ContainerBuilder(ProbeImage)
                .WithExtraHost(ConformanceFixture.ContainerHost, "host-gateway")
                .WithEntrypoint("/bin/sh", "-c")
                .WithCommand($"wget -qO- {url}")
                .WithWaitStrategy(Wait.ForUnixContainer().AddCustomWaitStrategy(new Immediate()))
                .Build();

            try
            {
                await container.StartAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (ContainerNotRunningException)
            {
                // See DockerRunner: a container that has already done its one job is not a failure.
            }

            var exitCode = await container.GetExitCodeAsync(timeout.Token).ConfigureAwait(false);
            var (stdout, stderr) = await container
                .GetLogsAsync(default, default, timestampsEnabled: false, timeout.Token)
                .ConfigureAwait(false);

            if (exitCode == 0 && stdout.Contains("\"status\"", StringComparison.Ordinal))
            {
                return new Result(true, "");
            }

            return new Result(
                false,
                $"a container could not reach the server at {url} (exit {exitCode}): "
                + $"{string.Concat(stderr, stdout).Trim()}. A host firewall rule blocking the Docker "
                + "virtual adapter is the usual cause; it is not a ps-ps defect.");
        }
        catch (Exception ex)
        {
            return new Result(false, $"Docker unavailable: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
        finally
        {
            if (container is not null)
            {
                await container.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>See <c>DockerRunner.RunsToCompletion</c>: the probe container exits at once, so the wait is
    /// done by <c>GetExitCodeAsync</c>, not by a startup strategy.</summary>
    private sealed class Immediate : IWaitUntil
    {
        public Task<bool> UntilAsync(IContainer container) => Task.FromResult(true);
    }
}
