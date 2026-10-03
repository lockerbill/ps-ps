using System.Diagnostics;
using Psps.Core.Paths;

namespace Psps.Core.Adapters;

/// <summary>The folder-scoped lease one <see cref="LeasedAdapter"/> keeps for its adapter instance (ADR-0024):
/// many writers share a folder, and <c>DeleteFolderIfEmptyAsync</c> takes it for itself.
///
/// <para>Drive, OneDrive and Dropbox delete a folder RECURSIVELY, so an adapter's "list, then delete if
/// empty" is only safe if nothing can land in the folder between the two calls. A writer takes a
/// <b>shared</b> lease on the folder it writes into and on every ancestor of it; the empty-folder delete
/// takes an <b>exclusive</b> lease on the folder itself. An exclusive waits for the shared holders on its
/// folder to leave, and while it is waiting or held no new shared lease on that folder is granted, so the
/// delete cannot be starved by a steady stream of writers and nothing new lands while it runs.</para>
///
/// <para>Keys are provider paths (<see cref="ProviderPath.Value"/>), compared ordinally. The partition root
/// is never a key: adapters never delete it. A shared lease is taken on its whole chain at once, all or
/// nothing, so a shared request never holds one folder while waiting for another; an exclusive covers ONE
/// folder. An exclusive wait is bounded by the caller's timeout and a timeout acquires nothing.</para>
///
/// <para>One lock guards the map; waiters park on a single <see cref="TaskCompletionSource"/> that is
/// completed and replaced on every release, and re-check their condition when it fires. Contention on one
/// adapter is a handful of requests, so a wake-everyone signal costs nothing worth a finer scheme.</para></summary>
internal sealed class FolderLeases
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = NewSignal();

    /// <summary>How many folders currently have a holder or a waiting exclusive. Zero once every lease has been
    /// released — the map never keeps an idle entry.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>A shared lease on <paramref name="folder"/> and every ancestor of it, for an operation that
    /// may create something inside <paramref name="folder"/>. Waits (for as long as it takes, or until
    /// <paramref name="ct"/> fires) while an exclusive lease is held or queued on any folder of the chain.
    /// Disposing the result releases it; a second dispose does nothing. A token already cancelled throws
    /// before anything is granted, even on a free chain or the root.</summary>
    public async Task<IDisposable> AcquireSharedAsync(ProviderPath folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keys = ChainOf(folder);
        if (keys.Length == 0)
        {
            return Lease.None;
        }

        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (keys.All(IsOpenToWritersLocked))
                {
                    foreach (var key in keys)
                    {
                        EntryLocked(key).Shared++;
                    }

                    return new Lease(this, keys, exclusive: false);
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>An exclusive lease on <paramref name="folder"/> alone. Waits for the shared holders on it (and
    /// any earlier exclusive) to leave, for at most <paramref name="timeout"/>; returns <c>null</c> when the
    /// wait runs out, having acquired nothing and no longer blocking anyone. Cancelling <paramref name="ct"/>
    /// throws, likewise leaving nothing behind; a token already cancelled throws before anything is granted,
    /// even on a free folder.</summary>
    public async Task<IDisposable?> TryAcquireExclusiveAsync(ProviderPath folder, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = folder.Value;
        var started = Stopwatch.GetTimestamp();
        var queued = false;

        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    var entry = EntryLocked(key);
                    if (entry.Shared == 0 && !entry.Exclusive)
                    {
                        if (queued)
                        {
                            entry.QueuedExclusives--;
                            queued = false;
                        }

                        entry.Exclusive = true;
                        return new Lease(this, [key], exclusive: true);
                    }

                    if (!queued)
                    {
                        entry.QueuedExclusives++;
                        queued = true;
                    }

                    changed = _changed.Task;
                }

                var remaining = timeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                try
                {
                    await changed.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return null;
                }
            }
        }
        finally
        {
            if (queued)
            {
                lock (_gate)
                {
                    _entries[key].QueuedExclusives--;
                    RemoveIfIdleLocked(key);

                    // The writers this exclusive held back may go now.
                    SignalLocked();
                }
            }
        }
    }

    /// <summary>The keys a shared lease on <paramref name="folder"/> covers: the folder and every ancestor,
    /// root excluded ("a/b/c" → "a", "a/b", "a/b/c").</summary>
    private static string[] ChainOf(ProviderPath folder)
    {
        if (folder.IsRoot)
        {
            return [];
        }

        var value = folder.Value;
        var keys = new List<string>();
        for (var slash = value.IndexOf('/', StringComparison.Ordinal); slash >= 0; slash = value.IndexOf('/', slash + 1))
        {
            keys.Add(value[..slash]);
        }

        keys.Add(value);
        return [.. keys];
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool IsOpenToWritersLocked(string key) =>
        !_entries.TryGetValue(key, out var entry) || (!entry.Exclusive && entry.QueuedExclusives == 0);

    private Entry EntryLocked(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _entries.Add(key, entry);
        }

        return entry;
    }

    private void RemoveIfIdleLocked(string key)
    {
        if (_entries.TryGetValue(key, out var entry) && entry is { Shared: 0, Exclusive: false, QueuedExclusives: 0 })
        {
            _entries.Remove(key);
        }
    }

    /// <summary>Wakes every waiter so each re-checks its condition. Continuations run asynchronously, never
    /// inline under the lock.</summary>
    private void SignalLocked()
    {
        var fired = _changed;
        _changed = NewSignal();
        fired.TrySetResult();
    }

    private void Release(string[] keys, bool exclusive)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                var entry = _entries[key];
                if (exclusive)
                {
                    entry.Exclusive = false;
                }
                else
                {
                    entry.Shared--;
                }

                RemoveIfIdleLocked(key);
            }

            SignalLocked();
        }
    }

    private sealed class Entry
    {
        public int Shared { get; set; }

        public bool Exclusive { get; set; }

        /// <summary>Exclusives waiting on this folder. Non-zero blocks new shared leases on it.</summary>
        public int QueuedExclusives { get; set; }
    }

    private sealed class Lease : IDisposable
    {
        private readonly FolderLeases? _owner;
        private readonly string[] _keys;
        private readonly bool _exclusive;
        private int _released;

        public Lease(FolderLeases owner, string[] keys, bool exclusive)
        {
            _owner = owner;
            _keys = keys;
            _exclusive = exclusive;
        }

        private Lease()
        {
            _keys = [];
        }

        /// <summary>A lease on nothing, for a target whose chain is empty (the partition root).</summary>
        public static Lease None { get; } = new();

        public void Dispose()
        {
            if (_owner is not null && Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.Release(_keys, _exclusive);
            }
        }
    }
}
