using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Services;

namespace Psps.Server.Hosting;

/// <summary>The M3 stand-in for DS §4.1's <c>upload-cleanup</c> job (M6 turns it into a real job): once
/// shortly after startup and then every ten minutes, abort every resumable upload whose
/// <c>upload.sessionTtl</c> has run out and delete the part-buffer directories of sessions that no longer
/// exist (DS §6.3).
///
/// <para>Registered after <see cref="StartupInitializer"/> so migrations and reservation reconciliation have
/// run first, and it never blocks readiness: <see cref="BackgroundService"/> does not await
/// <see cref="ExecuteAsync"/> from <c>StartAsync</c>. A failed sweep is logged and the loop continues — a
/// provider being unreachable must not take the cleanup loop down for the life of the process.</para></summary>
public sealed class UploadCleanupService(
    IServiceProvider services,
    ILogger<UploadCleanupService> log,
    TimeSpan? interval = null,
    TimeSpan? startupDelay = null) : BackgroundService
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMinutes(10);

    /// <summary>A short pause before the first sweep so it does not compete with the rest of startup; the
    /// host is already marked ready by then either way.</summary>
    private readonly TimeSpan _startupDelay = startupDelay ?? TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(_interval, stoppingToken).ConfigureAwait(false);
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
            var sessions = scope.ServiceProvider.GetRequiredService<UploadSessionService>();
            var expired = await sessions.CleanupExpiredAsync(ct).ConfigureAwait(false);

            // Orphan files are swept after the expired sessions, so a session removed just now has already
            // dropped its own directory and only genuinely stale ones are left.
            var orphans = await scope.ServiceProvider.GetRequiredService<PartBufferService>()
                .CleanOrphansAsync(ct)
                .ConfigureAwait(false);

            if (expired > 0 || orphans > 0)
            {
                log.LogInformation(
                    "Upload cleanup aborted {ExpiredCount} expired sessions and removed {OrphanCount} orphaned part-buffer directories",
                    expired,
                    orphans);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Upload cleanup sweep failed unexpectedly");
        }
    }
}
