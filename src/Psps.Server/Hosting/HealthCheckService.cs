using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Options;
using Psps.Core.Services;

namespace Psps.Server.Hosting;

/// <summary>The scheduled and on-demand halves of FS §4.3 / contracts.md "Health checks": a periodic sweep
/// every <see cref="IPspsSettings.Health"/><c>.Interval</c> (re-read every iteration, so a
/// <c>PATCH /v1/config health.interval</c> takes effect on the next tick without a restart) plus a listener on
/// the singleton <see cref="HealthCheckTrigger"/> that <see cref="Psps.Core.Services.UploadService"/> signals
/// after any upload-path provider failure. Both run each check in its own DI scope (<see cref="HealthService"/>
/// is scoped) and never let a failed check take the loop down with it.
///
/// <para>Registered AFTER <see cref="StartupInitializer"/> (DS §4.1 "schedule health checks → ready") so it
/// only starts once startup reconciliation has run; its own first sweep runs immediately in the background —
/// <see cref="Microsoft.Extensions.Hosting.BackgroundService"/> does not await <c>ExecuteAsync</c> from
/// <c>StartAsync</c>, so this never blocks the host (or readiness) from coming up.</para></summary>
public sealed class HealthCheckService(
    IServiceProvider services,
    IPspsSettings settings,
    HealthCheckTrigger trigger,
    ILogger<HealthCheckService> log,
    TimeSpan? debounceWindow = null) : BackgroundService
{
    /// <summary>An on-demand request for a partition already checked within this window is dropped
    /// (contracts.md): a burst of upload failures on the same partition should not spawn a check per
    /// failure. A constructor parameter (default 5 s) rather than a constant so a test can shrink it without
    /// waiting out the production window.</summary>
    private readonly TimeSpan _debounceWindow = debounceWindow ?? TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunScheduledSweepAsync(stoppingToken), RunOnDemandLoopAsync(stoppingToken));

    private async Task RunScheduledSweepAsync(CancellationToken ct)
    {
        // DS §4.1: the first sweep runs right away rather than waiting a full interval after startup.
        await SweepAsync(ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            var interval = settings.Health.Interval;
            if (interval <= TimeSpan.Zero)
            {
                // A misconfigured (non-positive) interval must not spin the loop hot; fall back to a sane
                // floor rather than treating it as "run continuously".
                interval = TimeSpan.FromSeconds(1);
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await SweepAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RunOnDemandLoopAsync(CancellationToken ct)
    {
        var lastCheckedAt = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        try
        {
            await foreach (var partitionId in trigger.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var now = DateTimeOffset.UtcNow;
                if (lastCheckedAt.TryGetValue(partitionId, out var last) && now - last < _debounceWindow)
                {
                    continue;
                }

                lastCheckedAt[partitionId] = now;
                await CheckOneAsync(partitionId, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var health = scope.ServiceProvider.GetRequiredService<HealthService>();
            await health.CheckAllAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Scheduled health sweep failed unexpectedly");
        }
    }

    private async Task CheckOneAsync(string partitionId, CancellationToken ct)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var health = scope.ServiceProvider.GetRequiredService<HealthService>();
            await health.CheckAsync(partitionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "On-demand health check for partition {PartitionId} failed unexpectedly", partitionId);
        }
    }
}
