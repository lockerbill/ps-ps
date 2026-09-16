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

                if (!await TryStartAsync(job, ct).ConfigureAwait(false))
                {
                    continue;
                }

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

    /// <summary>Claims a queued job. The queued → running write is CONDITIONAL: a cancel may be landing on
    /// the same row at the same moment, and exactly one of the two must win. Losing means the job was
    /// cancelled from under us, so nothing starts.</summary>
    private async Task<bool> TryStartAsync(Job job, CancellationToken ct)
    {
        var startedAt = clock.UtcNow;
        var started = await jobs.TryTransitionAsync(
            job.Id,
            JobStatus.Queued,
            JobStatus.Running,
            j => j.StartedAt = startedAt,
            ct).ConfigureAwait(false);

        if (started is null)
        {
            log.LogInformation("Job {JobId} ({JobKind}) was claimed or cancelled elsewhere; not starting it", job.Id, job.Kind);
            return false;
        }

        log.LogInformation("Job {JobId} ({JobKind}) started", job.Id, job.Kind);

        var task = Task.Run(() => ExecuteAsync(started, ct), CancellationToken.None);
        lock (_gate)
        {
            _running[started.Id] = task;
        }

        return true;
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

            // Before the handler runs, so everything it resolves from this scope knows whose work it is and
            // the job's own path locks do not refuse it (CurrentJob).
            scope.SetCurrentJob(job);

            var context = new JobContext(job, scopedJobs, clock);
            await handler.RunAsync(context, ct).ConfigureAwait(false);

            // Conditional, like the claim that started it: the handler has been writing progress and
            // checkpoints to this row all along, so the terminal write touches only the three columns it
            // owns — status, finished_at and the handler's result — and never stamps a stale in-memory
            // snapshot over them.
            var finishedAt = clock.UtcNow;
            var resultJson = context.ResultJson;
            var succeeded = await scopedJobs.TryTransitionAsync(
                job.Id,
                JobStatus.Running,
                JobStatus.Succeeded,
                j =>
                {
                    j.FinishedAt = finishedAt;
                    j.ResultJson = resultJson;
                },
                CancellationToken.None).ConfigureAwait(false);

            if (succeeded is null)
            {
                log.LogWarning(
                    "Job {JobId} ({JobKind}) finished, but its row was no longer running; leaving it as it stands",
                    job.Id,
                    job.Kind);
                return;
            }

            job.Status = JobStatus.Succeeded;
            job.FinishedAt = finishedAt;
            job.ResultJson = resultJson;
            log.LogInformation("Job {JobId} ({JobKind}) succeeded", job.Id, job.Kind);
        }
        catch (OperationCanceledException ex)
        {
            await FinishCancelledAsync(job, scopedJobs, ex, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await FailAsync(job, scopedJobs, ex).ConfigureAwait(false);
        }
    }

    /// <summary>Three different things raise <see cref="OperationCanceledException"/>, and they must not share
    /// an outcome:
    /// <list type="number">
    /// <item>the HOST is shutting down (<paramref name="ct"/> fired) — leave the row <c>running</c>, so
    /// startup recovery re-queues it from its checkpoint;</item>
    /// <item>someone asked (<c>cancel_requested</c>) — <c>cancelled</c>;</item>
    /// <item>anything else (a handler's own inner token, an HTTP client timeout) — <c>failed</c>. Leaving that
    /// case <c>running</c> would wedge a <c>maxConcurrent</c> slot until the next restart.</item>
    /// </list></summary>
    private async Task FinishCancelledAsync(Job job, IJobRepository scopedJobs, OperationCanceledException ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            log.LogInformation("Job {JobId} ({JobKind}) stopped by shutdown; it stays running for recovery", job.Id, job.Kind);
            return;
        }

        var fresh = await ReadAsync(job.Id, scopedJobs).ConfigureAwait(false);
        if (fresh?.CancelRequested != true)
        {
            await FailAsync(job, scopedJobs, ex).ConfigureAwait(false);
            return;
        }

        job.CancelRequested = true;
        job.Status = JobStatus.Cancelled;
        job.FinishedAt = clock.UtcNow;
        await SafeUpdateAsync(job, scopedJobs).ConfigureAwait(false);
        log.LogInformation("Job {JobId} ({JobKind}) cancelled", job.Id, job.Kind);
    }

    /// <summary>The message only — a stack trace is for the log, not for an API field (contracts.md "Jobs").</summary>
    private async Task FailAsync(Job job, IJobRepository scopedJobs, Exception ex)
    {
        job.Status = JobStatus.Failed;
        job.Error = ex.Message;
        job.FinishedAt = clock.UtcNow;
        await SafeUpdateAsync(job, scopedJobs).ConfigureAwait(false);
        log.LogError(ex, "Job {JobId} ({JobKind}) failed", job.Id, job.Kind);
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
