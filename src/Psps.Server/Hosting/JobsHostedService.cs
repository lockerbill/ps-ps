using Psps.Core.Jobs;

namespace Psps.Server.Hosting;

/// <summary>The runner loop (DS §8.9): re-queue whatever a crash left <c>running</c>, then poll forever —
/// once a second, or immediately when <see cref="JobSignal"/> is raised by an enqueue in this process.
///
/// <para>All the scheduling decisions live in <see cref="JobDispatcher"/>; this type owns only the timing and
/// the lifetime, which is what keeps those decisions testable without a host. Like every other
/// <see cref="BackgroundService"/> here it never blocks readiness, and its loop survives a failed poll —
/// <see cref="JobDispatcher.RunOnceAsync"/> does not throw.</para></summary>
public sealed class JobsHostedService(
    JobDispatcher dispatcher,
    JobSignal signal,
    ILogger<JobsHostedService> log,
    TimeSpan? pollInterval = null) : BackgroundService
{
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RecoverAsync(stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                await dispatcher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                await signal.WaitAsync(_pollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        try
        {
            await dispatcher.RecoverAfterRestartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A recovery that cannot read the job table must not stop the runner from serving new work; the
            // rows it would have re-queued are picked up by the next restart.
            log.LogWarning(ex, "Job recovery after restart failed");
        }
    }
}
