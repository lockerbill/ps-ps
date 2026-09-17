using System.Text.Json;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Jobs;

/// <summary>The job table as a service (FS §16): enqueue, read, cancel, and the write path's lock guard. It
/// never runs anything — that is <see cref="JobDispatcher"/>'s job — so it is a plain scoped service that any
/// endpoint or other service can depend on.</summary>
public sealed class JobService(IJobRepository jobs, IClock clock, JobSignal signal, CurrentJob currentJob)
{
    /// <summary>Creates a <c>queued</c> row and wakes the dispatcher. A <see cref="JobKinds.Singletons"/>
    /// kind that already has a queued or running row is refused with <see cref="JobConflictException"/>
    /// rather than silently deduplicated: the caller asked for a job and did not get one.</summary>
    public async Task<Job> EnqueueAsync(EnqueueJob request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (JobKinds.Singletons.Contains(request.Kind))
        {
            var active = await jobs.CountActiveByKindAsync(request.Kind, ct).ConfigureAwait(false);
            if (active > 0)
            {
                throw new JobConflictException($"A '{request.Kind}' job is already queued or running.");
            }
        }

        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = request.Kind,
            Status = JobStatus.Queued,
            ParamsJson = JsonSerializer.Serialize(request.Params),
            PartitionIdsJson = JsonSerializer.Serialize(request.PartitionIds),
            LockedPrefixesJson = JsonSerializer.Serialize(request.LockedPrefixes.Select(p => p.Value).ToList()),
            CreatedAt = clock.UtcNow,
        };

        await jobs.AddAsync(job, ct).ConfigureAwait(false);
        signal.Raise();
        return job;
    }

    public async Task<Job> GetAsync(string id, CancellationToken ct) =>
        await jobs.GetByIdAsync(id, ct).ConfigureAwait(false)
        ?? throw new NotFoundException($"Job '{id}' does not exist.");

    public Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct) =>
        jobs.ListAsync(status, kind, cursor, limit, ct);

    /// <summary>A queued job is cancelled on the spot (nothing has started, so its locks and reservations go
    /// with it); a running job only gets <c>cancel_requested</c> set, and stops when the handler next looks
    /// (DS §8.9). Cancelling something already finished is a <see cref="ConflictException"/>.
    ///
    /// <para>The queued case is a CONDITIONAL write. The dispatcher may be starting the very same row at the
    /// same moment, and a plain read-modify-write here would stamp <c>cancelled</c> over a job whose handler
    /// is already executing — releasing its path locks under it and leaving the runner to flip the row to
    /// <c>succeeded</c> afterwards. If the transition is lost, the job is running after all, and this falls
    /// through to the running branch.</para></summary>
    public async Task<Job> CancelAsync(string id, CancellationToken ct)
    {
        var job = await GetAsync(id, ct).ConfigureAwait(false);

        if (JobStatus.IsTerminal(job.Status))
        {
            throw new ConflictException($"Job '{id}' has already finished ({job.Status}).");
        }

        if (string.Equals(job.Status, JobStatus.Queued, StringComparison.Ordinal))
        {
            var now = clock.UtcNow;
            var cancelled = await jobs.TryTransitionAsync(
                id,
                JobStatus.Queued,
                JobStatus.Cancelled,
                j =>
                {
                    j.CancelRequested = true;
                    j.FinishedAt = now;
                },
                ct).ConfigureAwait(false);

            if (cancelled is not null)
            {
                return cancelled;
            }

            // Lost the race: re-read and treat it as whatever it actually is now.
            job = await GetAsync(id, ct).ConfigureAwait(false);
            if (JobStatus.IsTerminal(job.Status))
            {
                throw new ConflictException($"Job '{id}' has already finished ({job.Status}).");
            }
        }

        job.CancelRequested = true;
        await jobs.UpdateAsync(job, ct).ConfigureAwait(false);
        return job;
    }

    /// <summary>The write-path guard (FS §3.3, contracts.md "Jobs"): a queued or running job's locked prefix
    /// blocks a write at or under it, AND a write to any of its ancestors — so while <c>/a/b</c> is locked,
    /// <c>rm -r /a</c> is refused too, because it would delete the very subtree the job is working in. The
    /// comparison is by whole path SEGMENT, so a lock on <c>/a/b</c> leaves <c>/a/bc</c> writable.
    ///
    /// <para>Locks held by <see cref="CurrentJob"/> — the job whose handler is running on this scope — are
    /// skipped.</para></summary>
    public async Task EnsureNotLockedAsync(VirtualPath path, CancellationToken ct)
    {
        var active = await jobs.ListActiveAsync(ct).ConfigureAwait(false);
        var self = currentJob.Job?.Id;

        foreach (var job in active)
        {
            // A job's handler is not blocked by its own locks: a folder job locks the subtree it is rewriting
            // exactly so that nobody ELSE writes there.
            if (self is not null && string.Equals(job.Id, self, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var prefix in LockedPrefixesOf(job))
            {
                if (prefix.Equals(path) || prefix.IsAncestorOf(path) || path.IsAncestorOf(prefix))
                {
                    throw new JobConflictException(
                        $"'{path}' is locked by job {job.Id} ({job.Kind}), which holds '{prefix}'.");
                }
            }
        }
    }

    /// <summary>The first queued or running job that declares <paramref name="partitionId"/> AND holds at
    /// least one locked prefix, or null when there is none.
    ///
    /// <para>This is the guard a RESCAN takes (FS §11). A rescan rewrites index rows all over one partition,
    /// so it must not run beside a job that is itself rewriting paths there — a <c>folder-move</c> whose
    /// objects have not caught up with its rows yet would look to a rescan like half a tree missing and half
    /// a tree unknown. A job holding NO locks only reads (a <c>scrub</c>), and holding a rescan back for one
    /// would mean an operator could never reconcile a partition while the weekly sweep runs.</para></summary>
    public async Task<Job?> FindLockingJobAsync(string partitionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionId);

        foreach (var job in await jobs.ListActiveAsync(ct).ConfigureAwait(false))
        {
            if (LockedPrefixesOf(job).Count > 0 && PartitionIdsOf(job).Contains(partitionId, StringComparer.Ordinal))
            {
                return job;
            }
        }

        return null;
    }

    /// <summary>The job's <c>locked_prefixes_json</c> as paths. A row whose JSON is unreadable is treated as
    /// holding no locks at all rather than taken as a reason to fail every write in the system.</summary>
    public static IReadOnlyList<VirtualPath> LockedPrefixesOf(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return ReadPaths(job.LockedPrefixesJson);
    }

    /// <summary>The job's <c>partition_ids_json</c>. Empty means "performs no partition I/O".</summary>
    public static IReadOnlyList<string> PartitionIdsOf(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return ReadStrings(job.PartitionIdsJson);
    }

    private static IReadOnlyList<VirtualPath> ReadPaths(string json)
    {
        var values = ReadStrings(json);
        var paths = new List<VirtualPath>(values.Count);
        foreach (var value in values)
        {
            if (VirtualPath.TryParse(value, out var path, out _))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static IReadOnlyList<string> ReadStrings(string json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
