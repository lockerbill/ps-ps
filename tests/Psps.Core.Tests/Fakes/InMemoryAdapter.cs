using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Fakes;

/// <summary>In-memory <see cref="IStorageAdapter"/> fake over a <c>Dictionary&lt;string, byte[]&gt;</c> keyed
/// by provider path. Records every call in <see cref="Calls"/> (e.g. <c>"put a/.psps-upload-…"</c>,
/// <c>"move x -> y"</c>, <c>"delete x"</c>) and lets tests inject failures via <see cref="ThrowOn"/>.</summary>
public sealed class InMemoryAdapter : IStorageAdapter
{
    private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _modified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _md5 = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _contentType = new(StringComparer.Ordinal);

    public List<string> Calls { get; } = [];

    /// <summary>Optional list shared by two or more <see cref="InMemoryAdapter"/> instances (e.g. one per
    /// partition) so a test can assert relative call ORDER across adapters — <see cref="Calls"/> alone can't,
    /// since each adapter only sees its own calls.</summary>
    public List<string>? SharedCallLog { get; set; }

    public IReadOnlyDictionary<string, byte[]> Objects => _objects;

    public AdapterCapabilities Capabilities { get; set; } =
        AdapterCapabilities.ServerSideMove | AdapterCapabilities.ServerSideCopy | AdapterCapabilities.ReportsQuota |
        AdapterCapabilities.RangeRead | AdapterCapabilities.ProviderMd5;

    public bool Disposed { get; private set; }

    public long? CapacityBytes { get; set; }

    /// <summary>What <see cref="PutAsync"/> reports as the provider's own hash, and which algorithm it is
    /// (DS §5 / ADR-0016). Null by default: this fake computes an MD5 for its own bookkeeping but does not
    /// claim it as a PROVIDER hash unless a test says so.</summary>
    public string? ProviderHash { get; set; }

    public string? ProviderHashKindOnPut { get; set; }

    /// <summary>What <see cref="MoveAsync"/>/<see cref="CopyAsync"/> report as the transfer's new provider
    /// hash. Null by default — the fake's move preserves the object, so it reports "unchanged" the way
    /// LocalFs does; a test that wants to model S3's rewrite-on-copy sets both.</summary>
    public string? TransferProviderHash { get; set; }

    public string? TransferProviderHashKind { get; set; }

    /// <summary>Whether a listing/stat reports the object's MD5 at all. True (LocalFs, S3) is the common
    /// case; false is a provider that reports no content hash of its own, which is what makes a rescan read
    /// the object back to learn one.</summary>
    public bool ReportsMd5 { get; set; } = true;

    /// <summary>Whether a listing/stat reports the object's SHA-256 (Drive does). False by default, so the
    /// default fake reports at most an MD5.</summary>
    public bool ReportsSha256 { get; set; }

    /// <summary>Whether a listing/stat reports an mtime. False is a provider that says nothing about an
    /// object's age, which every sweep over "old" objects has to treat as "unknown", not as "old".</summary>
    public bool ReportsModified { get; set; } = true;

    /// <summary>Which algorithm <see cref="StatAsync"/> claims its provider hash is (ADR-0016). Null by
    /// default — like LocalFs, this fake exposes no provider hash at all. Set it and <see cref="StatAsync"/>
    /// reports the object's MD5 under that kind, which is the only checksum the fake really keeps.</summary>
    public string? StatProviderHashKind { get; set; }

    /// <summary>A lie: what <see cref="StatAsync"/> reports as the provider hash, whatever the bytes say —
    /// a provider whose stored object no longer matches what it was given. Only reported when
    /// <see cref="StatProviderHashKind"/> is set too, because a hash without a kind is not comparable.</summary>
    public string? StatProviderHashOverride { get; set; }

    /// <summary>A lie: the size <see cref="StatAsync"/> reports, whatever the object actually holds.</summary>
    public long? StatSizeOverride { get; set; }

    /// <summary>The <see cref="PutOptions"/> of every <see cref="PutAsync"/> call, in order — lets a test
    /// prove what Core forwarded to the adapter (content type, mtime, expected SHA-256).</summary>
    public List<PutOptions> PutOptionsSeen { get; } = [];

    /// <summary>When set, <see cref="OpenReadAsync"/> hands back only the first N bytes: a provider whose
    /// object no longer matches what the index records (DS §10.3 short read).</summary>
    public int? TruncateReadsTo { get; set; }

    /// <summary>When set, a fake upload session's <c>CompleteAsync</c> reports this size instead of the bytes
    /// it actually accepted — a provider that disagrees with what Core forwarded (DS §6.2 crash window).</summary>
    public long? CompletedSizeOverride { get; set; }

    /// <summary>When set, a fake session's <c>WritePartAsync</c> reads only this many bytes of the part it
    /// was handed instead of draining it — an adapter breaking DS §5's "read the content stream to
    /// end-of-stream" rule. Core must notice the short read itself, because everything downstream of it
    /// (the caller's hash) would otherwise be quietly wrong.</summary>
    public int? UnderConsumePartBytes { get; set; }

    public bool HealthOk { get; set; } = true;

    public string? HealthError { get; set; }

    /// <summary>When set, <see cref="CheckHealthAsync"/> waits this long (respecting <c>ct</c>) before doing
    /// anything else — a provider that is slow rather than broken, for exercising a caller's own timeout
    /// (M2.6: <c>HealthService</c>'s 30 s default).</summary>
    public TimeSpan? HealthDelay { get; set; }

    /// <summary>Return a non-null exception to make the named operation ("health"|"stat"|"read"|"put"|"list"|
    /// "move"|"copy"|"delete"|"ensure-folder"|"delete-folder-if-empty", and the session operations
    /// "begin-upload"|"resume-upload"|"write-part"|"complete-upload"|"abort-upload") throw for the given
    /// path — the listing prefix for "list", and <see cref="ProviderPath.Root"/> for "health", which takes no
    /// path of its own.</summary>
    public Func<string, ProviderPath, Exception?>? ThrowOn { get; set; }

    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        Record("health");

        if (HealthDelay is { } delay)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        CheckThrow("health", ProviderPath.Root);
        return new HealthResult(HealthOk, HealthError, new QuotaInfo(CapacityBytes, TotalBytes()));
    }

    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        Record("quota");
        return Task.FromResult(new QuotaInfo(CapacityBytes, TotalBytes()));
    }

    public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        Record($"stat {path}");
        CheckThrow("stat", path);

        if (MatchesNamesCaseInsensitively && !path.IsRoot)
        {
            return Task.FromResult(StatIgnoringCase(path));
        }

        if (!_objects.TryGetValue(path.Value, out var data))
        {
            return Task.FromResult<ObjectInfo?>(null);
        }

        var info = ToObjectInfo(path, data);
        return Task.FromResult<ObjectInfo?>(StatSizeOverride is { } size ? info with { Size = size } : info);
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        Record($"list {prefix}");
        CheckThrow("list", prefix);
        var prefixString = prefix.IsRoot ? "" : prefix.Value + "/";

        foreach (var (key, data) in _objects
            .Where(kv => prefix.IsRoot || kv.Key.StartsWith(prefixString, StringComparison.Ordinal))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList())
        {
            ct.ThrowIfCancellationRequested();

            if (!recursive && !prefix.IsRoot)
            {
                var relative = key[prefixString.Length..];
                if (relative.Contains('/', StringComparison.Ordinal))
                {
                    continue;
                }
            }

            await Task.Yield();
            yield return ToObjectInfo(ProviderPath.Parse(key), data);
        }
    }

    public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        var path = PathFromRef(@ref);
        Record($"read {path}");
        CheckThrow("read", path);

        if (!_objects.TryGetValue(path.Value, out var data))
        {
            throw new StorageNotFoundException("fake", $"'{path}' not found.");
        }

        var slice = data;
        if (range is { } r)
        {
            var end = r.End ?? data.Length - 1;
            var length = (int)(end - r.Start + 1);
            slice = data.AsSpan((int)r.Start, length).ToArray();
        }

        if (TruncateReadsTo is { } max && slice.Length > max)
        {
            slice = slice.AsSpan(0, max).ToArray();
        }

        return Task.FromResult<Stream>(new MemoryStream(slice, writable: false));
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        Record($"put {path}");
        PutOptionsSeen.Add(options);
        CheckThrow("put", path);

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var data = buffer.ToArray();
        var md5 = Convert.ToHexStringLower(MD5.HashData(data));

        _objects[path.Value] = data;
        _modified[path.Value] = options.Mtime ?? DateTimeOffset.UtcNow;
        _contentType[path.Value] = options.ContentType;
        _md5[path.Value] = md5;

        return new PutResult(NewRef(path), data.Length, md5, null, ProviderHash, $"\"{md5}\"", ProviderHashKindOnPut);
    }

    /// <summary>Opens a serialisable fake resumable session (DS §6.2). The object is created empty at
    /// <paramref name="path"/> and each forwarded part is appended to it, so a test can read the object back
    /// and see exactly the bytes — in exactly the order — Core forwarded.</summary>
    public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        Record($"begin-upload {path}");
        PutOptionsSeen.Add(options);
        CheckThrow("begin-upload", path);

        _objects[path.Value] = [];
        NewRef(path);
        _modified[path.Value] = options?.Mtime ?? DateTimeOffset.UtcNow;
        _contentType[path.Value] = options?.ContentType;
        _md5[path.Value] = null;

        return Task.FromResult<IUploadSession>(new FakeUploadSession(this, path, new IncrementalMd5(), 0, 1));
    }

    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        var state = JsonSerializer.Deserialize<FakeSessionState>(serializedState)
            ?? throw new StorageException("fake", "invalid upload session state.");

        var path = ProviderPath.Parse(state.Path);
        Record($"resume-upload {path}");
        CheckThrow("resume-upload", path);

        // The object may hold MORE than the state records — ADR-0017's crash window, straightened out by the
        // caller with RewindAsync. Fewer bytes than the state records is unrecoverable.
        if (!_objects.TryGetValue(path.Value, out var data) || data.Length < state.Bytes)
        {
            throw new StorageException("fake", "upload state does not match the object.");
        }

        return Task.FromResult<IUploadSession>(
            new FakeUploadSession(this, path, IncrementalMd5.Import(Convert.FromBase64String(state.Md5)), state.Bytes, state.NextPart));
    }

    public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var from = PathFromRef(@ref);
        Record($"move {from} -> {to}");
        CheckThrow("move", from);

        if (!_objects.Remove(from.Value, out var data))
        {
            throw new StorageNotFoundException("fake", $"'{from}' not found.");
        }

        _objects[to.Value] = data;
        MoveMeta(from.Value, to.Value);
        MoveId(from.Value, to.Value);

        var result = new TransferResult(MakeRef(to), TransferProviderHash, TransferProviderHashKind);
        return AfterMove is { } hook ? AfterMoveAsync(hook, to, result, ct) : Task.FromResult(result);
    }

    /// <summary>Awaited after a <see cref="MoveAsync"/> has moved the object and before it returns: the seam a
    /// test parks an operation on right after its provider move and before whatever it does next.</summary>
    public Func<ProviderPath, CancellationToken, Task>? AfterMove { get; set; }

    private static async Task<TransferResult> AfterMoveAsync(
        Func<ProviderPath, CancellationToken, Task> hook, ProviderPath to, TransferResult result, CancellationToken ct)
    {
        await hook(to, ct).ConfigureAwait(false);
        return result;
    }

    public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var from = PathFromRef(@ref);
        Record($"copy {from} -> {to}");
        CheckThrow("copy", from);

        if (!_objects.TryGetValue(from.Value, out var data))
        {
            throw new StorageNotFoundException("fake", $"'{from}' not found.");
        }

        _objects[to.Value] = (byte[])data.Clone();
        var copyRef = NewRef(to);
        _modified[to.Value] = _modified.GetValueOrDefault(from.Value);
        _md5[to.Value] = _md5.GetValueOrDefault(from.Value);
        _contentType[to.Value] = _contentType.GetValueOrDefault(from.Value);

        return Task.FromResult(new TransferResult(copyRef, TransferProviderHash, TransferProviderHashKind));
    }

    public Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        var path = PathFromRef(@ref);
        Record($"delete {path}");
        CheckThrow("delete", path);

        _objects.Remove(path.Value);
        _modified.Remove(path.Value);
        _md5.Remove(path.Value);
        _contentType.Remove(path.Value);
        ForgetId(path.Value);

        return Task.CompletedTask;
    }

    public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        Record($"ensure-folder {folder}");
        CheckThrow("ensure-folder", folder);
        return Task.CompletedTask;
    }

    public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        Record($"delete-folder-if-empty {folder}");
        CheckThrow("delete-folder-if-empty", folder);
        return Task.CompletedTask;
    }

    /// <summary>When true, <see cref="StatAsync"/> behaves like a case-insensitive provider (Dropbox,
    /// OneDrive, a case-insensitive LocalFs host): a path matches an object — or a folder implied by an
    /// object's path — whatever its case, and the returned <see cref="ObjectInfo.Path"/> carries the STORED
    /// spelling of the leaf segment (DS §5). The object store itself stays keyed ordinally.</summary>
    public bool MatchesNamesCaseInsensitively { get; set; }

    private ObjectInfo? StatIgnoringCase(ProviderPath path)
    {
        var file = _objects.Keys.FirstOrDefault(k => string.Equals(k, path.Value, StringComparison.OrdinalIgnoreCase));
        if (file is not null)
        {
            var stored = ProviderPath.Parse(file);
            return ToObjectInfo(stored, _objects[file]) with { Path = path.Parent.Combine(stored.Name) };
        }

        var depth = path.Segments.Length;
        foreach (var key in _objects.Keys)
        {
            var segments = key.Split('/');
            if (segments.Length <= depth)
            {
                continue;
            }

            var prefix = string.Join('/', segments.Take(depth));
            if (string.Equals(prefix, path.Value, StringComparison.OrdinalIgnoreCase))
            {
                return new ObjectInfo(path.Parent.Combine(segments[depth - 1]), MakeRef(ProviderPath.Parse(prefix)), true, 0, null, null, null, null, null);
            }
        }

        return null;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Record("dispose");
        return ValueTask.CompletedTask;
    }

    private void CheckThrow(string op, ProviderPath path)
    {
        var ex = ThrowOn?.Invoke(op, path);
        if (ex is not null)
        {
            throw ex;
        }
    }

    private void Record(string entry)
    {
        Calls.Add(entry);
        SharedCallLog?.Add(entry);
    }

    private long TotalBytes() => _objects.Values.Sum(v => (long)v.Length);

    private ObjectInfo ToObjectInfo(ProviderPath path, byte[] data)
    {
        var md5 = _md5.GetValueOrDefault(path.Value);
        var providerHash = StatProviderHashKind is null ? null : StatProviderHashOverride ?? md5;
        var reportedMd5 = ReportsMd5 ? md5 : null;
        return new ObjectInfo(
            path,
            MakeRef(path),
            false,
            data.Length,
            ReportsModified ? _modified.GetValueOrDefault(path.Value) : null,
            reportedMd5,
            ReportsSha256 ? Convert.ToHexStringLower(SHA256.HashData(data)) : null,
            providerHash,
            reportedMd5 is null ? null : $"\"{reportedMd5}\"",
            providerHash is null ? null : StatProviderHashKind);
    }

    private void MoveMeta(string from, string to)
    {
        if (_modified.Remove(from, out var modified))
        {
            _modified[to] = modified;
        }

        if (_md5.Remove(from, out var md5))
        {
            _md5[to] = md5;
        }

        if (_contentType.Remove(from, out var contentType))
        {
            _contentType[to] = contentType;
        }
    }

    /// <summary>Test hook: rewrites an object's bytes behind Core's back, so a persisted upload session's
    /// recorded byte count no longer matches the object and <see cref="ResumeUploadAsync"/> refuses it.</summary>
    public void OverwriteObjectBytes(ProviderPath path, byte[] data) => _objects[path.Value] = data;

    /// <summary>When true, refs name an object the way Drive, OneDrive and Dropbox do — by an id that a move
    /// keeps — instead of by its path (LocalFs, S3). A rename then leaves <c>provider_ref</c> unchanged, so
    /// nothing comparing refs can tell the object moved. Set it before the first object is written.</summary>
    public bool IdAddressed { get; set; }

    private const string IdPrefix = "#id-";
    private readonly Dictionary<string, string> _pathById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idByPath = new(StringComparer.Ordinal);
    private int _nextId;

    /// <summary>Where the object <paramref name="ref"/> names sits now (a path nothing is stored at when an
    /// id-addressed object is gone).</summary>
    public ProviderPath PathOf(ProviderRef @ref) => PathFromRef(@ref);

    /// <summary>The ref of a NEW object written at <paramref name="path"/> (a put, a copy, an upload).</summary>
    private ProviderRef NewRef(ProviderPath path)
    {
        if (!IdAddressed)
        {
            return new(path.Value);
        }

        ForgetId(path.Value);
        var id = (++_nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _pathById[id] = path.Value;
        _idByPath[path.Value] = id;
        return new(IdPrefix + id);
    }

    /// <summary>The ref of the object already at <paramref name="path"/>.</summary>
    private ProviderRef MakeRef(ProviderPath path) =>
        IdAddressed && _idByPath.TryGetValue(path.Value, out var id) ? new(IdPrefix + id) : IdAddressed ? NewRef(path) : new(path.Value);

    private ProviderPath PathFromRef(ProviderRef @ref)
    {
        if (!IdAddressed || !@ref.Json.StartsWith(IdPrefix, StringComparison.Ordinal))
        {
            return ProviderPath.Parse(@ref.Json);
        }

        var id = @ref.Json[IdPrefix.Length..];
        return _pathById.TryGetValue(id, out var path) ? ProviderPath.Parse(path) : ProviderPath.Parse($"gone/{id}");
    }

    private void MoveId(string from, string to)
    {
        ForgetId(to);
        if (_idByPath.Remove(from, out var id))
        {
            _pathById[id] = to;
            _idByPath[to] = id;
        }
    }

    private void ForgetId(string path)
    {
        if (_idByPath.Remove(path, out var id))
        {
            _pathById.Remove(id);
        }
    }

    private sealed record FakeSessionState(string Path, long Bytes, int NextPart, string Md5);

    /// <summary>Appends parts, in order, to the adapter's byte buffer for the session's path. Serialises to
    /// the bytes written so far, the next expected part number and the exported incremental MD5, so a second
    /// service instance can resume it exactly the way a real provider session is resumed.</summary>
    private sealed class FakeUploadSession(InMemoryAdapter adapter, ProviderPath path, IncrementalMd5 md5, long bytesAccepted, int nextPartNumber)
        : IUploadSession
    {
        private IncrementalMd5 _md5 = md5;
        private bool _finished;

        public long BytesAccepted { get; private set; } = bytesAccepted;

        public int NextPartNumber { get; private set; } = nextPartNumber;

        public bool SupportsUnorderedParts => false;

        public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(content);
            EnsureOpen();

            if (partNumber != NextPartNumber)
            {
                throw new StorageException("fake", $"expected part {NextPartNumber} but got {partNumber}.");
            }

            adapter.Record($"write-part {path}#{partNumber}");
            adapter.CheckThrow("write-part", path);

            byte[] data;
            if (adapter.UnderConsumePartBytes is { } take)
            {
                var partial = new byte[take];
                var taken = await content.ReadAtLeastAsync(partial, take, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                data = partial.AsSpan(0, taken).ToArray();
            }
            else
            {
                using var buffer = new MemoryStream();
                await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
                data = buffer.ToArray();

                if (data.Length != length)
                {
                    throw new StorageException("fake", $"part length mismatch: expected {length} got {data.Length}.");
                }
            }

            var existing = adapter._objects.GetValueOrDefault(path.Value, []);
            var combined = new byte[existing.Length + data.Length];
            existing.CopyTo(combined, 0);
            data.CopyTo(combined, existing.Length);
            adapter._objects[path.Value] = combined;

            _md5.Append(data);
            BytesAccepted += data.Length;
            NextPartNumber++;
            return new PartResult(partNumber, data.Length, null);
        }

        /// <summary>Drops everything the object holds past <paramref name="bytesAccepted"/> (ADR-0017). The MD5
        /// state needs no rewind: it was imported from the serialised state, which is exactly the position
        /// being rewound to.</summary>
        public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
        {
            EnsureOpen();
            adapter.Record($"rewind {path}@{bytesAccepted}");

            var existing = adapter._objects.GetValueOrDefault(path.Value, []);
            if (bytesAccepted > existing.Length)
            {
                throw new StorageException("fake", "upload state is ahead of the object.");
            }

            adapter._objects[path.Value] = existing[..(int)bytesAccepted];
            BytesAccepted = bytesAccepted;
            NextPartNumber = nextPartNumber;
            return Task.CompletedTask;
        }

        public Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
        {
            EnsureOpen();
            adapter.Record($"complete-upload {path}");
            adapter.CheckThrow("complete-upload", path);

            _finished = true;
            var md5Hex = Convert.ToHexStringLower(_md5.Finish());
            adapter._md5[path.Value] = md5Hex;

            return Task.FromResult(new PutResult(
                adapter.MakeRef(path),
                adapter.CompletedSizeOverride ?? BytesAccepted,
                md5Hex,
                null,
                adapter.ProviderHash,
                $"\"{md5Hex}\"",
                adapter.ProviderHashKindOnPut));
        }

        public Task AbortAsync(CancellationToken ct)
        {
            adapter.Record($"abort-upload {path}");
            adapter.CheckThrow("abort-upload", path);

            _finished = true;
            adapter._objects.Remove(path.Value);
            adapter._md5.Remove(path.Value);
            adapter._modified.Remove(path.Value);
            adapter._contentType.Remove(path.Value);
            adapter.ForgetId(path.Value);
            return Task.CompletedTask;
        }

        public string Serialize() =>
            JsonSerializer.Serialize(new FakeSessionState(path.Value, BytesAccepted, NextPartNumber, Convert.ToBase64String(_md5.Export())));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void EnsureOpen()
        {
            if (_finished)
            {
                throw new StorageException("fake", "upload session is already completed or aborted.");
            }
        }
    }
}
