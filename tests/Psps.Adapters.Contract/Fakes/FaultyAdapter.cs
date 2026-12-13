using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Fakes;

/// <summary>The knobs a <see cref="FaultyAdapter"/> reads on every call. Held separately from the adapter so
/// a test can keep a handle on them (via <see cref="FaultyAdapterControl"/>) and change them long after the
/// adapter itself was built — adapters are created lazily and cached by <c>AdapterRegistry</c>, so a test
/// that waited for the instance would be waiting for the very request it wants to fault.</summary>
public sealed class FaultyAdapterSettings
{
    /// <summary>Consulted before every delegated call. Return an exception to make that call throw it, or
    /// null to let it through. The operation name is one of the <see cref="FaultyAdapter"/> <c>Op*</c>
    /// constants. The path is null for <c>health</c>, <c>quota</c> and <c>resumeUpload</c> (which take no
    /// path at all) and for <c>read</c> and <c>delete</c> (which take a <c>ProviderRef</c>, whose shape is
    /// the provider's business, not a path); <c>move</c> and <c>copy</c> pass their DESTINATION path.</summary>
    public Func<string, ProviderPath?, Exception?>? FaultInjector { get; set; }

    /// <summary>Awaited before every delegated call — a provider that is slow rather than broken.</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>When set, <see cref="FaultyAdapter.OpenReadAsync"/> hands back a stream that ends after this
    /// many bytes: a provider object shorter than the size the index records (DS §10.3 short read).</summary>
    public long? TruncateReadsAt { get; set; }

    /// <summary>When set, <see cref="FaultyAdapter.OpenReadAsync"/> hands back a stream that throws
    /// <see cref="StorageUnavailableException"/> once this many bytes have been read: a provider connection
    /// that drops in the middle of a body.</summary>
    public long? FailReadsAt { get; set; }

    /// <summary>OR'd onto the wrapped adapter's own <see cref="AdapterCapabilities"/> — a test partition that
    /// needs to look like it has a capability the real LocalFs adapter underneath does not (M10.3:
    /// <see cref="AdapterCapabilities.RequiresUploadLength"/>) without standing up a whole fake provider.</summary>
    public AdapterCapabilities AdditionalCapabilities { get; set; }

    /// <summary>Cleared from the wrapped adapter's own <see cref="AdapterCapabilities"/> (applied after
    /// <see cref="AdditionalCapabilities"/> is OR'd in) — a test partition that needs to look like it LACKS a
    /// capability the real LocalFs adapter underneath has (M10.3: <see cref="AdapterCapabilities.CaseSensitive"/>,
    /// which <c>LocalFsAdapterFactory</c> sets from a real filesystem probe and so varies by CI platform).</summary>
    public AdapterCapabilities SuppressedCapabilities { get; set; }
}

/// <summary>Decorator over any <see cref="IStorageAdapter"/> that can be made to fail, stall or truncate on
/// demand (contracts.md). Everything it does not fault is delegated verbatim, so it can wrap a real adapter
/// and stay behaviourally identical until a test asks for trouble.</summary>
public sealed class FaultyAdapter(IStorageAdapter inner, FaultyAdapterSettings? settings = null) : IStorageAdapter
{
    public const string OpHealth = "health";
    public const string OpQuota = "quota";
    public const string OpStat = "stat";
    public const string OpList = "list";
    public const string OpRead = "read";
    public const string OpPut = "put";
    public const string OpBeginUpload = "beginUpload";
    public const string OpResumeUpload = "resumeUpload";
    public const string OpWritePart = "writePart";
    public const string OpRewind = "rewind";
    public const string OpComplete = "complete";
    public const string OpAbort = "abort";
    public const string OpSerialize = "serialize";
    public const string OpMove = "move";
    public const string OpCopy = "copy";
    public const string OpDelete = "delete";
    public const string OpEnsureFolder = "ensureFolder";
    public const string OpDeleteFolderIfEmpty = "deleteFolderIfEmpty";

    private readonly FaultyAdapterSettings _settings = settings ?? new FaultyAdapterSettings();

    /// <inheritdoc cref="FaultyAdapterSettings.FaultInjector"/>
    public Func<string, ProviderPath?, Exception?>? FaultInjector
    {
        get => _settings.FaultInjector;
        set => _settings.FaultInjector = value;
    }

    /// <inheritdoc cref="FaultyAdapterSettings.Latency"/>
    public TimeSpan Latency
    {
        get => _settings.Latency;
        set => _settings.Latency = value;
    }

    /// <inheritdoc cref="FaultyAdapterSettings.TruncateReadsAt"/>
    public long? TruncateReadsAt
    {
        get => _settings.TruncateReadsAt;
        set => _settings.TruncateReadsAt = value;
    }

    public AdapterCapabilities Capabilities =>
        (inner.Capabilities | _settings.AdditionalCapabilities) & ~_settings.SuppressedCapabilities;

    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        await GateAsync(OpHealth, null, ct).ConfigureAwait(false);
        return await inner.CheckHealthAsync(ct).ConfigureAwait(false);
    }

    public async Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        await GateAsync(OpQuota, null, ct).ConfigureAwait(false);
        return await inner.GetQuotaAsync(ct).ConfigureAwait(false);
    }

    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        await GateAsync(OpStat, path, ct).ConfigureAwait(false);
        return await inner.StatAsync(path, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(
        ProviderPath prefix,
        bool recursive,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await GateAsync(OpList, prefix, ct).ConfigureAwait(false);

        await foreach (var item in inner.ListAsync(prefix, recursive, ct).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        await GateAsync(OpRead, null, ct).ConfigureAwait(false);

        var stream = await inner.OpenReadAsync(@ref, range, ct).ConfigureAwait(false);

        if (_settings.FailReadsAt is { } failAt)
        {
            return new TruncatingStream(stream, failAt, fail: true);
        }

        return _settings.TruncateReadsAt is { } limit ? new TruncatingStream(stream, limit, fail: false) : stream;
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        await GateAsync(OpPut, path, ct).ConfigureAwait(false);
        return await inner.PutAsync(path, content, length, options, ct).ConfigureAwait(false);
    }

    /// <summary>The session is wrapped too, so a multipart upload can be broken part-way through and not
    /// only at the moment it is opened: every call on the returned <see cref="IUploadSession"/> goes through
    /// the same injector under the <c>writePart</c>/<c>rewind</c>/<c>complete</c>/<c>abort</c>/<c>serialize</c> ops.</summary>
    public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        await GateAsync(OpBeginUpload, path, ct).ConfigureAwait(false);
        return new FaultySession(await inner.BeginUploadAsync(path, totalLength, options, ct).ConfigureAwait(false), _settings);
    }

    /// <inheritdoc cref="BeginUploadAsync"/>
    public async Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        await GateAsync(OpResumeUpload, null, ct).ConfigureAwait(false);
        return new FaultySession(await inner.ResumeUploadAsync(serializedState, ct).ConfigureAwait(false), _settings);
    }

    public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        await GateAsync(OpMove, to, ct).ConfigureAwait(false);
        return await inner.MoveAsync(@ref, to, ct).ConfigureAwait(false);
    }

    public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        await GateAsync(OpCopy, to, ct).ConfigureAwait(false);
        return await inner.CopyAsync(@ref, to, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        await GateAsync(OpDelete, null, ct).ConfigureAwait(false);
        await inner.DeleteAsync(@ref, ct).ConfigureAwait(false);
    }

    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        await GateAsync(OpEnsureFolder, folder, ct).ConfigureAwait(false);
        await inner.EnsureFolderAsync(folder, ct).ConfigureAwait(false);
    }

    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        await GateAsync(OpDeleteFolderIfEmpty, folder, ct).ConfigureAwait(false);
        await inner.DeleteFolderIfEmptyAsync(folder, ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>Latency then fault, before the real call: an injected failure must look like a provider that
    /// never did the work, not one that did it and then reported an error.</summary>
    private Task GateAsync(string op, ProviderPath? path, CancellationToken ct) => GateAsync(_settings, op, path, ct);

    private static async Task GateAsync(FaultyAdapterSettings settings, string op, ProviderPath? path, CancellationToken ct)
    {
        if (settings.Latency > TimeSpan.Zero)
        {
            await Task.Delay(settings.Latency, ct).ConfigureAwait(false);
        }

        if (settings.FaultInjector?.Invoke(op, path) is { } fault)
        {
            throw fault;
        }
    }

    /// <summary>Decorator over the <see cref="IUploadSession"/> the inner adapter hands back, sharing the
    /// adapter's <see cref="FaultyAdapterSettings"/> so a test breaks a session with the same
    /// <see cref="FaultyAdapterControl"/> handle it uses for everything else. Ops: <c>writePart</c>,
    /// <c>rewind</c>, <c>complete</c>, <c>abort</c>, <c>serialize</c>; the path is always null (a session has no path of its
    /// own — the one it was opened on went through <c>beginUpload</c>).</summary>
    private sealed class FaultySession(IUploadSession inner, FaultyAdapterSettings settings) : IUploadSession
    {
        public long BytesAccepted => inner.BytesAccepted;

        public int NextPartNumber => inner.NextPartNumber;

        public bool SupportsUnorderedParts => inner.SupportsUnorderedParts;

        public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
        {
            await GateAsync(settings, OpWritePart, null, ct).ConfigureAwait(false);
            return await inner.WritePartAsync(partNumber, content, length, ct).ConfigureAwait(false);
        }

        public async Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
        {
            await GateAsync(settings, OpRewind, null, ct).ConfigureAwait(false);
            await inner.RewindAsync(bytesAccepted, nextPartNumber, ct).ConfigureAwait(false);
        }

        public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
        {
            await GateAsync(settings, OpComplete, null, ct).ConfigureAwait(false);
            return await inner.CompleteAsync(options, ct).ConfigureAwait(false);
        }

        public async Task AbortAsync(CancellationToken ct)
        {
            await GateAsync(settings, OpAbort, null, ct).ConfigureAwait(false);
            await inner.AbortAsync(ct).ConfigureAwait(false);
        }

        /// <summary><see cref="IUploadSession.Serialize"/> is synchronous, so the latency is a real
        /// <see cref="Thread.Sleep"/> rather than an awaited delay — blocking a test thread on purpose, never
        /// sync-over-async.</summary>
        public string Serialize()
        {
            if (settings.Latency > TimeSpan.Zero)
            {
                Thread.Sleep(settings.Latency);
            }

            if (settings.FaultInjector?.Invoke(OpSerialize, null) is { } fault)
            {
                throw fault;
            }

            return inner.Serialize();
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>Read-only pass-through that, after <c>limit</c> bytes, reports end-of-stream — or, with
    /// <c>fail</c>, throws the way a dropped provider connection does.</summary>
    private sealed class TruncatingStream(Stream inner, long limit, bool fail) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(new Span<byte>(buffer, offset, count));

        public override int Read(Span<byte> buffer)
        {
            var allowed = Clamp(buffer.Length);
            if (allowed == 0)
            {
                return Ended(buffer.Length);
            }

            var n = inner.Read(buffer[..allowed]);
            _read += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var allowed = Clamp(buffer.Length);
            if (allowed == 0)
            {
                return Ended(buffer.Length);
            }

            var n = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            _read += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int Clamp(int wanted) => (int)Math.Min(wanted, Math.Max(0, limit - _read));

        private int Ended(int wanted) =>
            fail && wanted > 0
                ? throw new StorageUnavailableException("faulty", $"The connection dropped after {_read} bytes.")
                : 0;
    }
}
