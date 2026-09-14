using System.Collections.Concurrent;

namespace Psps.Adapters.GoogleDrive;

/// <summary>A mutex per string key, created on demand and dropped when the last waiter leaves (DS §5.2).
/// <see cref="FolderIdCache"/> uses one keyed by provider path so that sixteen uploads racing into the same
/// new folder issue one <c>files.create</c> between them rather than sixteen — Drive happily creates sixteen
/// folders with the same name in the same parent, and the adapter would then have to pick one and orphan the
/// rest.
///
/// <para>Reference counted rather than left to grow: a long-running server resolves a lot of distinct paths,
/// and a dictionary that only ever gains entries is a slow leak.</para></summary>
internal sealed class KeyedAsyncLock
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);

        var entry = Rent(key);

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry, held: false);
            throw;
        }

        return new Handle(this, key, entry);
    }

    private Entry Rent(string key)
    {
        while (true)
        {
            var entry = _entries.GetOrAdd(key, _ => new Entry());

            lock (entry.Gate)
            {
                // The entry could have been retired between GetOrAdd and this lock; if so, try again and
                // get (or create) whatever replaced it.
                if (!entry.Retired)
                {
                    entry.Waiters++;
                    return entry;
                }
            }
        }
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held)
        {
            entry.Semaphore.Release();
        }

        lock (entry.Gate)
        {
            entry.Waiters--;
            if (entry.Waiters > 0)
            {
                return;
            }

            entry.Retired = true;
        }

        _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        entry.Semaphore.Dispose();
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public Lock Gate { get; } = new();

        public int Waiters { get; set; }

        public bool Retired { get; set; }
    }

    private sealed class Handle(KeyedAsyncLock owner, string key, Entry entry) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            owner.Release(key, entry, held: true);
        }
    }
}
