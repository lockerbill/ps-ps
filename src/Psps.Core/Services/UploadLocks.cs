namespace Psps.Core.Services;

/// <summary>Per-upload mutual exclusion for resumable sessions (DS §6.2). Session state lives in the
/// <c>uploads</c> row and is re-hydrated on every request, so two concurrent part requests for the same
/// upload would otherwise race at the forward/buffer decision and at the row write that follows it. A
/// singleton: the dictionary must be process-wide, not per request scope.
///
/// <para>Entries are reference-counted so an upload's semaphore is disposed as soon as nothing holds or
/// awaits it — a long-lived server sees thousands of uploads and must not accumulate one semaphore per id
/// forever.</para></summary>
public sealed class UploadLocks
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>How many uploads currently have a live semaphore. Diagnostics and tests only.</summary>
    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>How many callers hold or await <paramref name="uploadId"/>'s lock right now; 0 when none.
    /// Diagnostics and tests only: it is how a fact knows a request is parked behind another part of the same
    /// upload, which nothing else a client can see reveals.</summary>
    public int ContendersFor(string uploadId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(uploadId, out var entry) ? entry.Waiters : 0;
        }
    }

    /// <summary>Waits for exclusive access to <paramref name="uploadId"/>. Dispose the result to release it.</summary>
    public async Task<IDisposable> AcquireAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);

        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(uploadId, out var existing))
            {
                existing = new Entry();
                _entries[uploadId] = existing;
            }

            existing.Waiters++;
            entry = existing;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Drop(uploadId, entry);
            throw;
        }

        return new Releaser(this, uploadId, entry);
    }

    private void Drop(string uploadId, Entry entry)
    {
        lock (_gate)
        {
            entry.Waiters--;
            if (entry.Waiters > 0)
            {
                return;
            }

            // Only remove the entry we are holding: a racing AcquireAsync that already replaced it must not
            // lose its own semaphore.
            if (_entries.TryGetValue(uploadId, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(uploadId);
            }

            entry.Semaphore.Dispose();
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>Holders plus waiters; guarded by the owner's <c>_gate</c>.</summary>
        public int Waiters { get; set; }
    }

    private sealed class Releaser(UploadLocks owner, string uploadId, Entry entry) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            entry.Semaphore.Release();
            owner.Drop(uploadId, entry);
        }
    }
}
