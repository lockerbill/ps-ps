using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Time;

namespace Psps.Core.Jobs;

/// <summary>The runner's brain (DS §8.9). A host drives it with
/// <c>while (!ct.IsCancellationRequested) { await RunOnceAsync(ct); await signal.WaitAsync(1s, ct); }</c> — all
/// the timing lives there, all the decisions live here, which is what makes the scheduling rules testable
/// without a host.
///
/// <para>One poll starts as many queued jobs as the rules allow, oldest first: the global
/// <c>jobs.maxConcurrent</c> cap, per-partition exclusivity (a job never starts while a running job declares
/// one of its partitions), and the singleton kinds. Path locks are NOT enforced here — the write path enforces
/// them through <see cref="JobService.EnsureNotLockedAsync"/>.</para>
///
/// <para><paramref name="jobs"/> is the dispatcher's own repository for polling and status writes. The
/// dispatcher outlives any one request, so a host must hand it an implementation that does not hold a
/// database connection between calls (the server's <c>ScopedJobRepository</c>); each RUNNING job instead gets
/// a whole <see cref="IJobScope"/> of its own from <paramref name="scopes"/>, which it keeps for its run.</para></summary>
public sealed class JobDispatcher(
    Func<IJobScope> scopes,
    IJobRepository jobs,
    IReadOnlySet<string> singletonKinds,
    IPspsSettings settings,
    IClock clock,
    ILogger<JobDispatcher> log)
{
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>How many job tasks this dispatcher still has in flight. Diagnostics and tests only.</summary>
    public int InFlightCount
    {
        get
        {
            lock (_gate)
            {
                return _running.Count;
            }
        }
    }

    /// <summary>One poll. Never throws: a failure to read or write the job table is logged and retried at the
    /// next tick, because a runner loop that dies on a transient database error is a runner that never comes
    /// back.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            Reap();

            var maxConcurrent = Math.Max(1, settings.Jobs.MaxConcurrent);
            if (InFlightCount >= maxConcurrent)
            {
                return;
            }

            var active = await jobs.ListActiveAsync(ct).ConfigureAwait(false);
            var running = active.Where(j => string.Equals(j.Status, JobStatus.Running, StringComparison.Ordinal)).ToList();

            var busyPartitions = new HashSet<string>(running.SelectMany(JobService.PartitionIdsOf), StringComparer.Ordinal);
            var busyKinds = new HashSet<string>(running.Select(j => j.Kind), StringComparer.Ordinal);
            var inFlight = Math.Max(running.Count, InFlightCount);

            foreach (var job in active)
            {
                if (inFlight >= maxConcurrent)
                {
                    break;
                }

                if (!string.Equals(job.Status, JobStatus.Queued, StringComparison.Ordinal) || IsTracked(job.Id))
                {
                    continue;
                }

                var partitionIds = JobService.PartitionIdsOf(job);
                if (partitionIds.Any(busyPartitions.Contains))
                {
                    continue;
                }

                if (singletonKinds.Contains(job.Kind) && busyKinds.Contains(job.Kind))
                {
                    continue;
                }

                await StartAsync(job, ct).ConfigureAwait(false);

                foreach (var partitionId in partitionIds)
                {
                    busyPartitions.Add(partitionId);
                }

                busyKinds.Add(job.Kind);
                inFlight++;
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown: the loop that calls this is stopping anyway.
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Job dispatcher poll failed");
        }
    }

    /// <summary>A row left <c>running</c> by a crash belongs to a process that no longer exists, so it is put
    /// back in the queue with its <c>checkpoint_json</c> intact and resumed from there (DS §8.9). Runs once,
    /// before the first poll.</summary>
    public async Task RecoverAfterRestartAsync(CancellationToken ct)
    {
        var stale = await jobs.ListRunningAsync(ct).ConfigureAwait(false);
        if (stale.Count == 0)
        {
            return;
        }

        foreach (var job in stale)
        {
            job.Status = JobStatus.Queued;
            await jobs.UpdateAsync(job, ct).ConfigureAwait(false);
        }

        log.LogInformation("Re-queued {JobCount} job(s) left running by a previous process", stale.Count);
    }

    /// <summary>Awaits every job task in flight right now. For tests and for an orderly shutdown; new jobs
    /// started after the call are not awaited.</summary>
    public Task DrainAsync()
    {
        Task[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _running.Values];
        }

        return Task.WhenAll(snapshot);
    }

    private bool IsTracked(string jobId)
    {
        lock (_gate)
        {
            return _running.ContainsKey(jobId);
        }
    }

    private void Reap()
    {
        lock (_gate)
        {
            foreach (var (id, task) in _running.Where(e => e.Value.IsCompleted).ToList())
            {
                _running.Remove(id);

                // ExecuteAsync swallows everything, so this only ever observes a fault from the scope factory
                // itself; observing it keeps it off the finalizer's unobserved-exception path either way.
                if (task.IsFaulted)
                {
                    log.LogWarning(task.Exception, "Job {JobId} ended with an unobserved failure", id);
                }
            }
        }
    }

    private async Task StartAsync(Job job, CancellationToken ct)
    {
        job.Status = JobStatus.Running;
        job.StartedAt = clock.UtcNow;
        await jobs.UpdateAsync(job, ct).ConfigureAwait(false);

        log.LogInformation("Job {JobId} ({JobKind}) started", job.Id, job.Kind);

        var task = Task.Run(() => ExecuteAsync(job, ct), CancellationToken.None);
        lock (_gate)
        {
            _running[job.Id] = task;
        }
    }

    /// <summary>Runs one job to its terminal state on a scope of its own. Never throws.</summary>
    private async Task ExecuteAsync(Job job, CancellationToken ct)
    {
        await using var scope = scopes();
        var scopedJobs = scope.Jobs;

        try
        {
            var handler = scope.Resolve(job.Kind)
                ?? throw new InvalidOperationException($"no handler for kind '{job.Kind}'");

            await handler.RunAsync(new JobContext(job, scopedJobs, clock), ct).ConfigureAwait(false);

            job.Status = JobStatus.Succeeded;
            job.FinishedAt = clock.UtcNow;
            await scopedJobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
            log.LogInformation("Job {JobId} ({JobKind}) succeeded", job.Id, job.Kind);
        }
        catch (OperationCanceledException)
        {
            await FinishCancelledOrLeaveRunningAsync(job, scopedJobs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The message only — a stack trace is for the log, not for an API field (contracts.md "Jobs").
            job.Status = JobStatus.Failed;
            job.Error = ex.Message;
            job.FinishedAt = clock.UtcNow;
            await SafeUpdateAsync(job, scopedJobs).ConfigureAwait(false);
            log.LogError(ex, "Job {JobId} ({JobKind}) failed", job.Id, job.Kind);
        }
    }

    /// <summary>A cancelled handler is only "cancelled" if someone actually asked: the same
    /// <see cref="OperationCanceledException"/> is what a host shutdown produces, and a job stopped by
    /// shutdown must stay <c>running</c> so startup recovery re-queues it from its checkpoint.</summary>
    private async Task FinishCancelledOrLeaveRunningAsync(Job job, IJobRepository scopedJobs)
    {
        var fresh = await ReadAsync(job.Id, scopedJobs).ConfigureAwait(false);
        if (fresh?.CancelRequested != true)
        {
            log.LogInformation("Job {JobId} ({JobKind}) stopped without a cancel request; it stays queued for recovery", job.Id, job.Kind);
            return;
        }

        job.CancelRequested = true;
        job.Status = JobStatus.Cancelled;
        job.FinishedAt = clock.UtcNow;
        await SafeUpdateAsync(job, scopedJobs).ConfigureAwait(false);
        log.LogInformation("Job {JobId} ({JobKind}) cancelled", job.Id, job.Kind);
    }

    private async Task<Job?> ReadAsync(string id, IJobRepository scopedJobs)
    {
        try
        {
            return await scopedJobs.GetByIdAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not re-read job {JobId}", id);
            return null;
        }
    }

    private async Task SafeUpdateAsync(Job job, IJobRepository scopedJobs)
    {
        try
        {
            await scopedJobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not record the terminal state of job {JobId}", job.Id);
        }
    }
}
