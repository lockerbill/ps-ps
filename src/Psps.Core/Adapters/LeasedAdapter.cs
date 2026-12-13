using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Core.Adapters;

/// <summary>What <see cref="AdapterRegistry"/> hands out: a pass-through decorator that counts the work in
/// flight on the adapter underneath it, so a retired instance is disposed only once nothing is using it any
/// more (M4 review I2).
///
/// <para>Retiring is not disposing. A config edit or an <see cref="AdapterRegistry.InvalidateAsync"/> takes
/// the instance out of the cache — <see cref="Retire"/> — but a request that is already running on it holds
/// the real adapter until it finishes. Disposing an S3 adapter closes the shared <c>AmazonS3Client</c>,
/// which would fail every in-flight request and kill open download streams mid-body; that is exactly what
/// this wrapper prevents.</para>
///
/// <para>A lease spans the work, not the call: the lease an <see cref="OpenReadAsync"/> takes is released
/// when the caller disposes the STREAM it returned, and the lease a <see cref="BeginUploadAsync"/> takes is
/// released by the first of the session's <c>CompleteAsync</c> / <c>AbortAsync</c> / <c>DisposeAsync</c>
/// (once, whichever comes first). The inner adapter is disposed when the wrapper has been retired AND the
/// count has reached zero, whichever of the two happens last.</para>
///
/// <para>It also keeps the instance's <b>folder lease</b> (ADR-0024, DS §5.2). Drive, OneDrive and Dropbox
/// delete a folder recursively, so <see cref="DeleteFolderIfEmptyAsync"/> — list, then delete when the
/// listing was empty — would take with it anything that landed in between. Every call that can create
/// something inside a folder takes a shared lease on that folder and its ancestors: <see cref="PutAsync"/>,
/// <see cref="BeginUploadAsync"/> and <see cref="ResumeUploadAsync"/> (the file's parent chain, held by the
/// session until the first of complete/abort/dispose, like its instance lease), <see cref="MoveAsync"/> and
/// <see cref="CopyAsync"/> (the destination's parent chain), <see cref="EnsureFolderAsync"/> (the folder's
/// own chain). <see cref="DeleteFolderIfEmptyAsync"/> takes the folder exclusively, waiting at most
/// <see cref="FolderDeleteWait"/>; a wait that runs out answers as "not empty" without calling the adapter.
/// The lease is per instance and in-process, which is exactly the scope of the race: one process
/// (ADR-0004), one adapter instance per partition at a time. A session object only lives for one request,
/// so the delete also asks <see cref="IOpenUploads"/>, under the lease, whether an upload spanning several
/// requests is still writing into the folder (ADR-0032).</para>
///
/// <para>An adapter that advertises <see cref="AdapterCapabilities.AtomicEmptyFolderDelete"/> (S3, whose
/// delete removes one marker and nothing else) takes no folder lease at all: none of the calls above waits
/// or holds anything, and its sessions serialise the adapter's own state unwrapped. The partition root is
/// never a lease key and never deleted: <see cref="DeleteFolderIfEmptyAsync"/> on it returns at once.</para></summary>
internal sealed class LeasedAdapter(
    IStorageAdapter inner,
    TimeSpan? folderDeleteWait = null,
    ILogger? log = null,
    string? partitionName = null,
    IOpenUploads? openUploads = null,
    string? partitionId = null) : IStorageAdapter
{
    /// <summary>How long an empty-folder delete waits for the writers inside the folder to leave.</summary>
    internal static readonly TimeSpan DefaultFolderDeleteWait = TimeSpan.FromSeconds(5);

    private readonly FolderLeases _folders = new();
    private readonly ILogger _log = log ?? NullLogger.Instance;
    private readonly string? _partitionName = partitionName;

    /// <summary>Asked under the exclusive lease before an empty-folder delete reaches the adapter (ADR-0032);
    /// null when the registry has none or the partition id is unknown.</summary>
    private readonly IOpenUploads? _openUploads = partitionId is null ? null : openUploads;
    private readonly string? _partitionId = partitionId;

    /// <summary>False for an adapter whose empty-folder delete cannot lose content
    /// (<see cref="AdapterCapabilities.AtomicEmptyFolderDelete"/>): then no call takes a folder lease.</summary>
    private readonly bool _leasesFolders = !inner.Capabilities.HasFlag(AdapterCapabilities.AtomicEmptyFolderDelete);

    private int _leases;
    private int _retired;
    private int _disposed;

    /// <summary>The adapter the factory actually built. For tests, which assert on the instance rather than
    /// on the wrapper the registry hands out.</summary>
    public IStorageAdapter Inner { get; } = inner;

    /// <summary>The bound on <see cref="DeleteFolderIfEmptyAsync"/>'s wait for its folder's exclusive lease:
    /// <see cref="DefaultFolderDeleteWait"/> unless a test passes a shorter one.</summary>
    internal TimeSpan FolderDeleteWait { get; } = folderDeleteWait ?? DefaultFolderDeleteWait;

    public AdapterCapabilities Capabilities => Inner.Capabilities;

    /// <summary>How many folders the instance's folder lease currently tracks. For tests.</summary>
    internal int FolderLeaseCount => _folders.Count;

    /// <summary>Whether <see cref="Retire"/> has been called — the instance has been superseded (a config edit,
    /// a reauth) or dropped (the partition was removed). What <see cref="AdapterRegistry"/> checks before it
    /// writes back a token this instance rotated: a superseded adapter must not overwrite what its successor
    /// was built from (ADR-0026).</summary>
    public bool IsRetired => Volatile.Read(ref _retired) == 1;

    /// <summary>Takes the instance out of service. It is disposed here if nothing is using it, and otherwise
    /// by whichever operation happens to release the last lease.
    ///
    /// <para><see cref="Interlocked.Exchange(ref int, int)"/> rather than a volatile write, because this and
    /// <see cref="ExitAsync"/> are a store-then-load pair on each side of the same two fields — the one
    /// ordering a release/acquire write does NOT give you. Without a full fence here, this method could read
    /// a lease count taken before a concurrent exit's decrement while that exit reads a retired flag from
    /// before this store, and neither would dispose.</para></summary>
    public ValueTask Retire()
    {
        Interlocked.Exchange(ref _retired, 1);
        return Volatile.Read(ref _leases) == 0 ? DisposeInnerOnceAsync() : ValueTask.CompletedTask;
    }

    /// <summary>A caller must not dispose an adapter the registry owns, but if one does it retires the
    /// instance rather than tearing it down under everyone else's requests.</summary>
    public ValueTask DisposeAsync() => Retire();

    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        Enter();
        try
        {
            return await Inner.CheckHealthAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    public async Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        Enter();
        try
        {
            return await Inner.GetQuotaAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        Enter();
        try
        {
            return await Inner.StatAsync(path, ct).ConfigureAwait(false);
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The lease covers the whole enumeration, not just the call that started it: a listing keeps
    /// making provider requests for as long as the caller keeps pulling pages.</summary>
    public async IAsyncEnumerable<ObjectInfo> ListAsync(
        ProviderPath prefix,
        bool recursive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Enter();
        try
        {
            await foreach (var item in Inner.ListAsync(prefix, recursive, ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The lease passes to the returned stream — a download reads from the provider long after
    /// <c>OpenReadAsync</c> returned.</summary>
    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        Enter();
        try
        {
            var stream = await Inner.OpenReadAsync(@ref, range, ct).ConfigureAwait(false);
            return new LeasedStream(stream, this);
        }
        catch
        {
            await ExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        Enter();
        try
        {
            using (await AcquireWriterAsync(path.Parent, ct).ConfigureAwait(false))
            {
                return await Inner.PutAsync(path, content, length, options, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The lease passes to the returned session, which lives across many requests — the instance
    /// lease and the folder lease on the file's parent chain alike.</summary>
    public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        Enter();
        IDisposable? folderLease = null;
        try
        {
            folderLease = await AcquireWriterAsync(path.Parent, ct).ConfigureAwait(false);
            var session = await Inner.BeginUploadAsync(path, totalLength, options, ct).ConfigureAwait(false);
            return new LeasedSession(session, this, folderLease, _leasesFolders ? path : null);
        }
        catch
        {
            folderLease?.Dispose();
            await ExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Like <see cref="BeginUploadAsync"/>. An adapter's state names no path Core can read, so the
    /// state a <see cref="LeasedSession"/> serialises carries its target beside the adapter's own
    /// (<see cref="SessionState"/>); that is where this reads the folder lease's target from, handing the
    /// adapter back exactly the state it wrote. A state with no target around it (a row written before
    /// ADR-0024) is passed through unchanged, and its session takes no folder lease. On an adapter that takes
    /// no folder lease an envelope is still unwrapped (a row an earlier build wrote for it), and the session
    /// serialises unwrapped from then on.</summary>
    public async Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        var (target, adapterState) = SessionState.Unwrap(serializedState);

        Enter();
        IDisposable? folderLease = null;
        try
        {
            var leaseTarget = _leasesFolders ? target : null;
            if (leaseTarget is { } path)
            {
                folderLease = await _folders.AcquireSharedAsync(path.Parent, ct).ConfigureAwait(false);
            }

            var session = await Inner.ResumeUploadAsync(adapterState, ct).ConfigureAwait(false);
            return new LeasedSession(session, this, folderLease, leaseTarget);
        }
        catch
        {
            folderLease?.Dispose();
            await ExitAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Leases the destination's parent chain only. The source is an opaque ref, and taking a child
    /// OUT of a folder can only make a concurrent delete's listing say "not empty" — a folder left behind,
    /// never content lost (ADR-0024).</summary>
    public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        Enter();
        try
        {
            using (await AcquireWriterAsync(to.Parent, ct).ConfigureAwait(false))
            {
                return await Inner.MoveAsync(@ref, to, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        Enter();
        try
        {
            using (await AcquireWriterAsync(to.Parent, ct).ConfigureAwait(false))
            {
                return await Inner.CopyAsync(@ref, to, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        Enter();
        try
        {
            await Inner.DeleteAsync(@ref, ct).ConfigureAwait(false);
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        Enter();
        try
        {
            using (await AcquireWriterAsync(folder, ct).ConfigureAwait(false))
            {
                await Inner.EnsureFolderAsync(folder, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Runs the adapter's list-then-delete under an exclusive lease on <paramref name="folder"/>, so
    /// nothing can land in it between the two. A wait longer than <see cref="FolderDeleteWait"/> gives up and
    /// returns without calling the adapter — the same answer as a folder that is not empty, which every
    /// caller already treats as best effort (DS §5.2).
    ///
    /// <para>Holding the lease, it then asks the <see cref="IOpenUploads"/> it was given whether an open
    /// multi-request upload has its temporary object under the folder (ADR-0032): between two requests of
    /// such an upload no session holds the folder, and on Drive, OneDrive and Dropbox the temporary object
    /// does not exist yet, so the provider's listing would call the folder empty. "Yes" returns like "not
    /// empty", logged at Debug. A failing probe propagates, and the folder is left; every caller is best
    /// effort.</para>
    ///
    /// <para>The partition root is never deleted and never a lease key, so it returns at once. An adapter
    /// with <see cref="AdapterCapabilities.AtomicEmptyFolderDelete"/> is called straight away: its delete
    /// cannot take anything that lands meanwhile, so it neither waits for writers nor holds them back, and is
    /// never probed.</para></summary>
    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return;
        }

        Enter();
        try
        {
            if (!_leasesFolders)
            {
                await Inner.DeleteFolderIfEmptyAsync(folder, ct).ConfigureAwait(false);
                return;
            }

            using var exclusive = await _folders.TryAcquireExclusiveAsync(folder, FolderDeleteWait, ct).ConfigureAwait(false);
            if (exclusive is null)
            {
                _log.LogDebug(
                    "Empty-folder delete of {Path} on partition {Partition} gave up after waiting {WaitMs} ms for writers in the folder; leaving it",
                    folder.Value,
                    _partitionName,
                    (long)FolderDeleteWait.TotalMilliseconds);
                return;
            }

            // Under the exclusive lease, so no begin or resume can slip in between this answer and the delete.
            if (_openUploads is not null &&
                await _openUploads.AnyUnderAsync(_partitionId!, folder, ct).ConfigureAwait(false))
            {
                _log.LogDebug(
                    "Empty-folder delete of {Path} on partition {Partition} skipped: an open upload is writing into it",
                    folder.Value,
                    _partitionName);
                return;
            }

            await Inner.DeleteFolderIfEmptyAsync(folder, ct).ConfigureAwait(false);
        }
        finally
        {
            await ExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A writer's shared lease on <paramref name="folder"/>'s chain, or a lease on nothing for an
    /// adapter that takes no folder lease.</summary>
    private Task<IDisposable> AcquireWriterAsync(ProviderPath folder, CancellationToken ct) =>
        _leasesFolders ? _folders.AcquireSharedAsync(folder, ct) : Task.FromResult<IDisposable>(NoLease.Instance);

    private void Enter() => Interlocked.Increment(ref _leases);

    /// <summary>Releases one lease, disposing the instance if that was the last one and it has already been
    /// retired. Both this and <see cref="Retire"/> store one field and then read the other, so both need a
    /// full fence between the two — here it is the <see cref="Interlocked.Decrement(ref int)"/> — for a
    /// concurrent pair to be seen by at least one of them: either <c>Retire</c> sees the lease still held
    /// and leaves the disposal to this exit, or this exit sees the retired flag, or both do.
    /// <see cref="DisposeInnerOnceAsync"/> makes that last case harmless.</summary>
    private ValueTask ExitAsync() =>
        Interlocked.Decrement(ref _leases) == 0 && Volatile.Read(ref _retired) == 1
            ? DisposeInnerOnceAsync()
            : ValueTask.CompletedTask;

    private ValueTask DisposeInnerOnceAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? Inner.DisposeAsync() : ValueTask.CompletedTask;

    /// <summary>The lease an adapter without folder leases hands its writers: nothing to release.</summary>
    private sealed class NoLease : IDisposable
    {
        public static NoLease Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    /// <summary>Holds its adapter's lease for as long as the download is open, and releases it exactly once
    /// when the caller closes the stream (synchronously or asynchronously).</summary>
    private sealed class LeasedStream(Stream inner, LeasedAdapter owner) : Stream
    {
        private int _released;
        private int _innerDisposed;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <summary><see cref="Stream.DisposeAsync"/>'s base implementation ends up in
        /// <see cref="Dispose(bool)"/>, so the inner stream is claimed once and whichever of the two paths
        /// gets there first is the one that closes it.</summary>
        public override async ValueTask DisposeAsync()
        {
            if (ClaimInner())
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }

            await ReleaseAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (ClaimInner())
                {
                    inner.Dispose();
                }

                // A synchronous Dispose cannot await the adapter's teardown; the wrapper's own bookkeeping
                // is synchronous, and only the (rare) last-lease disposal is left to run unobserved.
                _ = ReleaseAsync();
            }

            base.Dispose(disposing);
        }

        private bool ClaimInner() => Interlocked.Exchange(ref _innerDisposed, 1) == 0;

        private ValueTask ReleaseAsync() =>
            Interlocked.Exchange(ref _released, 1) == 0 ? owner.ExitAsync() : ValueTask.CompletedTask;
    }

    /// <summary>Holds its adapter's lease — and the folder lease on its target's parent chain, when it has
    /// one — for the life of the upload session, releasing both exactly once on the first of
    /// <c>CompleteAsync</c>, <c>AbortAsync</c> and <c>DisposeAsync</c>: a session that completed is still
    /// disposed by its caller, and that second call must not release a lease twice.</summary>
    private sealed class LeasedSession(IUploadSession inner, LeasedAdapter owner, IDisposable? folderLease, ProviderPath? target) : IUploadSession
    {
        private int _released;

        public long BytesAccepted => inner.BytesAccepted;

        public int NextPartNumber => inner.NextPartNumber;

        public bool SupportsUnorderedParts => inner.SupportsUnorderedParts;

        public Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct) =>
            inner.WritePartAsync(partNumber, content, length, ct);

        public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct) =>
            inner.RewindAsync(bytesAccepted, nextPartNumber, ct);

        /// <summary>The adapter's state, wrapped with the session's target so a later
        /// <see cref="LeasedAdapter.ResumeUploadAsync"/> can lease the same folders. A session resumed from an
        /// unwrapped state has no target and serialises exactly as the adapter does.</summary>
        public string Serialize() =>
            target is { } path ? SessionState.Wrap(path, inner.Serialize()) : inner.Serialize();

        public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
        {
            try
            {
                return await inner.CompleteAsync(options, ct).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseAsync().ConfigureAwait(false);
            }
        }

        public async Task AbortAsync(CancellationToken ct)
        {
            try
            {
                await inner.AbortAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await ReleaseAsync().ConfigureAwait(false);
        }

        private ValueTask ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            folderLease?.Dispose();
            return owner.ExitAsync();
        }
    }

    /// <summary>What a <see cref="LeasedSession"/> stores in <c>uploads.provider_session_json</c>: the
    /// adapter's own state, verbatim as a string, beside the session's target provider path —
    /// <c>{"folderLeaseTarget":"a/b/.psps-upload-…","adapterState":"…"}</c>. Only this wrapper reads or writes
    /// it; the adapter never sees the envelope (ADR-0024).</summary>
    internal static class SessionState
    {
        private const string TargetProperty = "folderLeaseTarget";
        private const string AdapterStateProperty = "adapterState";

        public static string Wrap(ProviderPath target, string adapterState)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString(TargetProperty, target.Value);
                writer.WriteString(AdapterStateProperty, adapterState);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        /// <summary>The target and the adapter's own state from a wrapped state; for anything else — JSON that
        /// is not exactly this envelope, or not JSON at all — no target and the input unchanged.</summary>
        public static (ProviderPath? Target, string AdapterState) Unwrap(string serialized)
        {
            ArgumentNullException.ThrowIfNull(serialized);

            try
            {
                using var document = JsonDocument.Parse(serialized);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.EnumerateObject().Count() == 2
                    && root.TryGetProperty(TargetProperty, out var target)
                    && target.ValueKind == JsonValueKind.String
                    && root.TryGetProperty(AdapterStateProperty, out var adapterState)
                    && adapterState.ValueKind == JsonValueKind.String)
                {
                    return (new ProviderPath(target.GetString()!), adapterState.GetString()!);
                }
            }
            catch (JsonException)
            {
                // Not JSON: an adapter's own state in whatever form it chose, passed through below.
            }

            return (null, serialized);
        }
    }
}
