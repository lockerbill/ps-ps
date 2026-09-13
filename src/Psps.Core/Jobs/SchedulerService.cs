using System.Diagnostics.CodeAnalysis;
using Cronos;
using Microsoft.Extensions.Logging;
using Psps.Core.Errors;
using Psps.Core.Options;

namespace Psps.Core.Jobs;

/// <summary>The cron tick (DS §8.9). <see cref="RunOnceAsync"/> is called on every pass of the runner loop
/// and enqueues the scheduled singleton jobs whose cron expression has fired since the previous pass.
///
/// <para><b>No catch-up storm.</b> The last-tick baseline lives in memory only, and the FIRST call for a kind
/// establishes it from that call's <c>now</c> rather than from a persisted timestamp. A process that has been
/// down for a day therefore resumes at the next occurrence instead of enqueueing every occurrence it missed —
/// which is the right answer for housekeeping sweeps, where one run does all the work the skipped ones would
/// have.</para>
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
/// check-then-set that claims an occurrence, so exactly one caller per kind per boundary enqueues. The
/// enqueue itself stays OUTSIDE the lock: it is I/O, and the claim has already been made.</para></summary>
public sealed class SchedulerService(
    Func<EnqueueJob, CancellationToken, Task> enqueue,
    IPspsSettings settings,
    ILogger<SchedulerService> log)
{
    /// <summary>The scheduled kinds and the setting each reads. Only the two kinds M6 has handlers for are
    /// here; DS §8.9's other scheduled kinds join the list as their handlers land.</summary>
    private static readonly (string Kind, Func<PspsOptions, string> Schedule)[] Scheduled =
    [
        (JobKinds.TrashPurge, options => options.Trash.PurgeSchedule),
        (JobKinds.UploadCleanup, options => options.Upload.CleanupSchedule),
    ];

    /// <summary>Guards <see cref="_lastTick"/> and <see cref="_warned"/>. Concurrent writes to a plain
    /// <see cref="Dictionary{TKey,TValue}"/> can corrupt a bucket chain and leave a later lookup spinning for
    /// ever, so this is correctness, not just tidiness.</summary>
    private readonly Lock _state = new();

    private readonly Dictionary<string, DateTimeOffset> _lastTick = new(StringComparer.Ordinal);

    /// <summary>The <c>kind|expression</c> pairs already complained about, so a schedule that stays broken is
    /// one log line rather than one a second.</summary>
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    /// <summary>Enqueues whatever is due at <paramref name="now"/>. Idempotent within one occurrence: calling
    /// it twice between two boundaries enqueues once.</summary>
    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var options = settings.Current;

        foreach (var (kind, readSchedule) in Scheduled)
        {
            ct.ThrowIfCancellationRequested();

            var schedule = readSchedule(options);
            if (!TryParse(kind, schedule, out var expression))
            {
                continue;
            }

            if (!TryClaim(kind, expression, now))
            {
                continue;
            }

            await EnqueueAsync(kind, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Claims this kind's occurrence at <paramref name="now"/>, or reports that there is nothing to
    /// claim. The whole read-compare-write is one critical section: two callers that both read the previous
    /// baseline would both decide the boundary had been crossed and both enqueue, which is exactly the
    /// double-run the singleton rule exists to prevent. The FIRST call for a kind only establishes the
    /// baseline (DS §8.9's no-catch-up rule) and claims nothing.</summary>
    private bool TryClaim(string kind, CronExpression expression, DateTimeOffset now)
    {
        lock (_state)
        {
            if (!_lastTick.TryGetValue(kind, out var lastTick))
            {
                _lastTick[kind] = now;
                return false;
            }

            var next = expression.GetNextOccurrence(lastTick.UtcDateTime, inclusive: false);
            if (next is null || next > now.UtcDateTime)
            {
                return false;
            }

            _lastTick[kind] = now;
            return true;
        }
    }

    private async Task EnqueueAsync(string kind, CancellationToken ct)
    {
        try
        {
            await enqueue(new EnqueueJob(kind, new object(), [], []), ct).ConfigureAwait(false);
            log.LogInformation("Scheduled job {Kind} enqueued", kind);
        }
        catch (JobConflictException)
        {
            // The previous run has not finished. Skipping this occurrence is the point of the singleton rule.
            log.LogDebug("Skipped the scheduled {Kind}: an instance is already queued or running", kind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Failed to enqueue the scheduled {Kind}", kind);
        }
    }

    private bool TryParse(string kind, string schedule, [NotNullWhen(true)] out CronExpression? expression)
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
                first = _warned.Add($"{kind}|{schedule}");
            }

            if (first)
            {
                log.LogWarning(
                    ex,
                    "The cron expression configured for {Kind} is not valid, so it will not be scheduled",
                    kind);
            }

            expression = null;
            return false;
        }
    }
}
