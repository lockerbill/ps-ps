using System.Diagnostics.CodeAnalysis;
using Cronos;
using Microsoft.Extensions.Logging;
using Psps.Core.Errors;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Options;

namespace Psps.Core.Jobs;

/// <summary>The cron tick (DS §8.9). <see cref="RunOnceAsync"/> is called on every pass of the runner loop
/// and enqueues the scheduled singleton jobs whose cron expression has fired since the previous pass.
///
/// <para><b>No catch-up storm, but no missed sweep either.</b> The last-tick baseline is PERSISTED per entry
/// (<see cref="ISchedulerBaselineStore"/>, <c>scheduler.lastTick.&lt;entry&gt;</c>), read once on the first
/// tick an entry gets in this process and rewritten on every claim. A process that has been down across a
/// boundary therefore runs that occurrence on its first tick back; a process that has been down across
/// SEVERAL runs it exactly once, because claiming moves the baseline to <c>now</c> rather than to the
/// boundary it claimed — which is the right answer for housekeeping sweeps, where one run does all the work
/// the skipped ones would have. An entry with no stored baseline (a first start, a new entry, an unreadable
/// row) takes it from the current tick and claims nothing.</para>
///
/// <para><b>One at a time.</b> Every scheduled kind is a <see cref="JobKinds.Singletons"/> kind, so an
/// occurrence that arrives while the previous run is still queued or running is dropped
/// (<see cref="JobConflictException"/>) rather than queued behind it. The baseline advances either way: a
/// suppressed occurrence is skipped, never retried a second later.</para>
///
/// <para><b>Never throws.</b> A bad cron expression, a refused enqueue or an unreachable index must not take
/// the runner loop down with them; each is logged and the tick moves on to the next kind.</para>
///
/// <para><b>Thread-safe.</b> This is a singleton, and the runner loop is not the only thing that ticks it —
/// an acceptance test drives <see cref="RunOnceAsync"/> in its own loop on the same instance. Every read and
/// write of the mutable state below is therefore taken under <see cref="_state"/>, including the
/// check-then-set that claims an occurrence, so exactly one caller per entry per boundary enqueues. The
/// enqueue itself stays OUTSIDE the lock: it is I/O, and the claim has already been made.</para></summary>
public sealed class SchedulerService(
    Func<EnqueueJob, CancellationToken, Task> enqueue,
    IPspsSettings settings,
    ISchedulerBaselineStore baselines,
    ILogger<SchedulerService> log)
{
    /// <summary>The scheduled ENTRIES and what each one enqueues (DS §8.9). An entry is not the same thing as
    /// a kind: <c>scrub-metadata</c> and <c>scrub-full</c> are both <see cref="JobKinds.Scrub"/> jobs on
    /// different schedules with different parameters, so the baseline and the "bad cron" warning are keyed by
    /// <c>Entry</c>. Keying them by kind would let whichever entry is evaluated first consume the other's
    /// occurrence, and the weekly sampled full scrub would silently never run.
    ///
    /// <para><c>Params</c> is read at tick time rather than baked into the table, so a
    /// <c>PATCH /v1/config</c> of <c>integrity.fullScrubSamplePercent</c> takes effect on the next
    /// occurrence.</para></summary>
    private static readonly (string Entry, string Kind, Func<PspsOptions, string> Schedule, Func<PspsOptions, object> Params)[] Scheduled =
    [
        (JobKinds.TrashPurge, JobKinds.TrashPurge, options => options.Trash.PurgeSchedule, _ => new object()),
        (JobKinds.UploadCleanup, JobKinds.UploadCleanup, options => options.Upload.CleanupSchedule, _ => new object()),
        ("scrub-metadata", JobKinds.Scrub, options => options.Integrity.MetadataScrubSchedule,
            _ => new ScrubParams(ScrubLevels.Metadata, null, null)),
        ("scrub-full", JobKinds.Scrub, options => options.Integrity.FullScrubSchedule,
            options => new ScrubParams(ScrubLevels.Full, null, options.Integrity.FullScrubSamplePercent)),
        (JobKinds.IndexSnapshot, JobKinds.IndexSnapshot, options => options.Index.SnapshotSchedule, _ => new object()),
    ];

    /// <summary>Guards <see cref="_lastTick"/> and <see cref="_warned"/>. Concurrent writes to a plain
    /// <see cref="Dictionary{TKey,TValue}"/> can corrupt a bucket chain and leave a later lookup spinning for
    /// ever, so this is correctness, not just tidiness.</summary>
    private readonly Lock _state = new();

    private readonly Dictionary<string, DateTimeOffset> _lastTick = new(StringComparer.Ordinal);

    /// <summary>The entries whose stored baseline this process has already looked for. The store is read at
    /// most once per entry per process: it is the RESTART that the persisted value exists for, and every
    /// tick after the first has a more recent in-memory value anyway.</summary>
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);

    /// <summary>The <c>entry|expression</c> pairs already complained about, so a schedule that stays broken
    /// is one log line rather than one a second.</summary>
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    /// <summary>Enqueues whatever is due at <paramref name="now"/>. Idempotent within one occurrence: calling
    /// it twice between two boundaries enqueues once per ENTRY.</summary>
    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var options = settings.Current;

        foreach (var (entry, kind, readSchedule, readParams) in Scheduled)
        {
            ct.ThrowIfCancellationRequested();

            var schedule = readSchedule(options);
            if (!TryParse(entry, schedule, out var expression))
            {
                continue;
            }

            await LoadBaselineAsync(entry, now, ct).ConfigureAwait(false);

            if (!TryClaim(entry, expression, now))
            {
                continue;
            }

            await PersistBaselineAsync(entry, now, ct).ConfigureAwait(false);
            await EnqueueAsync(entry, kind, readParams(options), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads this entry's stored baseline, once per process. A stored value becomes the in-memory
    /// baseline, so the first tick after a restart can see the boundary the downtime crossed; no stored value
    /// means the baseline is established from <paramref name="now"/> and written out, so the NEXT restart
    /// has one.
    ///
    /// <para>The store is I/O and stays outside the lock. Two ticks racing here both read, but only the one
    /// that wins <see cref="_loaded"/> installs what it read — and the write that follows is idempotent.</para></summary>
    private async Task LoadBaselineAsync(string entry, DateTimeOffset now, CancellationToken ct)
    {
        lock (_state)
        {
            if (_loaded.Contains(entry))
            {
                return;
            }
        }

        DateTimeOffset? stored;
        try
        {
            stored = await baselines.GetAsync(entry, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreadable store must not stop the sweep: fall back to the in-memory baseline, which is
            // what the scheduler had before the baseline was persisted at all.
            log.LogWarning(ex, "Could not read the stored schedule baseline for {Entry}; using this tick as the baseline", entry);
            stored = null;
        }

        bool fresh;
        lock (_state)
        {
            if (!_loaded.Add(entry))
            {
                return;
            }

            _lastTick[entry] = stored ?? now;
            fresh = stored is null;
        }

        if (fresh)
        {
            await PersistBaselineAsync(entry, now, ct).ConfigureAwait(false);
        }
    }

    private async Task PersistBaselineAsync(string entry, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await baselines.SetAsync(entry, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Losing one write costs one replayed (or skipped) occurrence after a restart, never correctness
            // in this process — and never the runner loop.
            log.LogWarning(ex, "Could not store the schedule baseline for {Entry}", entry);
        }
    }

    /// <summary>Claims this entry's occurrence at <paramref name="now"/>, or reports that there is nothing to
    /// claim. The whole read-compare-write is one critical section: two callers that both read the previous
    /// baseline would both decide the boundary had been crossed and both enqueue, which is exactly the
    /// double-run the singleton rule exists to prevent. <see cref="LoadBaselineAsync"/> has already put a
    /// baseline in place by the time this runs, so a missing one can only mean that load lost its race and
    /// there is nothing to claim yet.</summary>
    private bool TryClaim(string entry, CronExpression expression, DateTimeOffset now)
    {
        lock (_state)
        {
            if (!_lastTick.TryGetValue(entry, out var lastTick))
            {
                return false;
            }

            var next = expression.GetNextOccurrence(lastTick.UtcDateTime, inclusive: false);
            if (next is null || next > now.UtcDateTime)
            {
                return false;
            }

            _lastTick[entry] = now;
            return true;
        }
    }

    private async Task EnqueueAsync(string entry, string kind, object parameters, CancellationToken ct)
    {
        try
        {
            await enqueue(new EnqueueJob(kind, parameters, [], []), ct).ConfigureAwait(false);
            log.LogInformation("Scheduled job {Entry} enqueued", entry);
        }
        catch (JobConflictException)
        {
            // The previous run has not finished. Skipping this occurrence is the point of the singleton rule,
            // and it is also what keeps the two scrub entries from queueing behind one another.
            log.LogDebug("Skipped the scheduled {Entry}: an instance of {Kind} is already queued or running", entry, kind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Failed to enqueue the scheduled {Entry}", entry);
        }
    }

    private bool TryParse(string entry, string schedule, [NotNullWhen(true)] out CronExpression? expression)
    {
        try
        {
            expression = CronExpression.Parse(schedule, CronFormat.Standard);
            return true;
        }
        catch (CronFormatException ex)
        {
            bool first;
            lock (_state)
            {
                first = _warned.Add($"{entry}|{schedule}");
            }

            if (first)
            {
                log.LogWarning(
                    ex,
                    "The cron expression configured for {Entry} is not valid, so it will not be scheduled",
                    entry);
            }

            expression = null;
            return false;
        }
    }
}
