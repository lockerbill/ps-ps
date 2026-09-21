using System.Collections.Concurrent;
using Psps.Core.Time;

namespace Psps.Core.Security;

/// <summary>Per-share password lockout (DS §9.4: "failed password attempts counted per token, lock 15 min
/// after 10"). Registered as a singleton: the count has to survive the request scope, and a share guessed at
/// from ten connections at once must still only get ten attempts.
///
/// <para>Deliberately in memory and not in the index. It is a defence against online guessing, which a
/// restart does not help an attacker continue any faster than starting over, and writing a row per wrong
/// password would hand an anonymous endpoint a write amplifier.</para></summary>
public sealed class ShareLockout(IClock clock)
{
    public const int MaxFailures = 10;

    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(15);

    /// <summary>Above this many tracked shares, <see cref="RecordFailure"/> sweeps the elapsed locks it
    /// passes. Below it the dictionary is too small to be worth walking.</summary>
    private const int SweepThreshold = 64;

    /// <summary>Keyed by share id, never by token — the token is a secret and this table outlives the
    /// request. Bounded by the number of shares that exist, since a failure is only ever recorded for a share
    /// that was found.</summary>
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Failures recorded since the last time <see cref="_entries"/>'s size was actually checked.
    /// <see cref="ConcurrentDictionary{TKey,TValue}.Count"/> briefly takes every internal bucket lock, so
    /// evaluating it on every single failure would cost more than the sweep it decides whether to run; this
    /// gates that check to once every <see cref="SweepThreshold"/> calls instead.</summary>
    private long _callsSinceSizeCheck;

    public bool IsLocked(string shareId, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;

        if (!_entries.TryGetValue(shareId, out var entry) || entry.LockedUntil is not { } until)
        {
            return false;
        }

        var left = until - clock.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            return false;
        }

        remaining = left;
        return true;
    }

    /// <summary>Counts one wrong password. The <see cref="MaxFailures"/>th in a row starts the lock and
    /// resets the counter, so a lock that elapses costs the next attacker the full ten again.</summary>
    public void RecordFailure(string shareId)
    {
        var now = clock.UtcNow;

        // AddOrUpdate's delegate is pure and may run more than once under contention; the value it finally
        // installs is the one read from the entry it replaced, so no increment is lost.
        _entries.AddOrUpdate(
            shareId,
            static (_, state) => Next(Entry.Fresh, state),
            static (_, existing, state) => Next(existing, state),
            now);

        if (Interlocked.Increment(ref _callsSinceSizeCheck) >= SweepThreshold)
        {
            Interlocked.Exchange(ref _callsSinceSizeCheck, 0);

            if (_entries.Count > SweepThreshold)
            {
                Sweep(now);
            }
        }
    }

    public void Reset(string shareId) => _entries.TryRemove(shareId, out _);

    private static Entry Next(Entry current, DateTimeOffset now)
    {
        // An elapsed lock is forgotten before anything is counted: the failures that produced it are spent.
        var entry = current.LockedUntil is { } until && until <= now ? Entry.Fresh : current;

        if (entry.LockedUntil is not null)
        {
            // Already locked. Further attempts are refused before the password is ever checked, so this is
            // only reachable by a race; it must not extend the lock indefinitely.
            return entry;
        }

        var failures = entry.Failures + 1;
        return failures >= MaxFailures ? new Entry(0, now + Duration) : new Entry(failures, null);
    }

    /// <summary>Drops the entries whose lock has elapsed and whose counter is therefore back at zero — the
    /// only ones that carry no state worth keeping.</summary>
    private void Sweep(DateTimeOffset now)
    {
        foreach (var (shareId, entry) in _entries)
        {
            if (entry is { Failures: 0, LockedUntil: { } until } && until <= now)
            {
                // Remove only if it is still the value we judged: a failure recorded in between wins.
                _entries.TryRemove(new KeyValuePair<string, Entry>(shareId, entry));
            }
        }
    }

    private sealed record Entry(int Failures, DateTimeOffset? LockedUntil)
    {
        public static readonly Entry Fresh = new(0, null);
    }
}
