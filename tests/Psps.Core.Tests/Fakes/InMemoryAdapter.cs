using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Psps.Core.Abstractions.Storage;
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

    /// <summary>The <see cref="PutOptions"/> of every <see cref="PutAsync"/> call, in order — lets a test
    /// prove what Core forwarded to the adapter (content type, mtime, expected SHA-256).</summary>
    public List<PutOptions> PutOptionsSeen { get; } = [];

    /// <summary>When set, <see cref="OpenReadAsync"/> hands back only the first N bytes: a provider whose
    /// object no longer matches what the index records (DS §10.3 short read).</summary>
    public int? TruncateReadsTo { get; set; }

    public bool HealthOk { get; set; } = true;

    public string? HealthError { get; set; }

    /// <summary>When set, <see cref="CheckHealthAsync"/> waits this long (respecting <c>ct</c>) before doing
    /// anything else — a provider that is slow rather than broken, for exercising a caller's own timeout
    /// (M2.6: <c>HealthService</c>'s 30 s default).</summary>
    public TimeSpan? HealthDelay { get; set; }

    /// <summary>Return a non-null exception to make the named operation ("health"|"stat"|"read"|"put"|
    /// "move"|"copy"|"delete"|"ensure-folder"|"delete-folder-if-empty") throw for the given path. The path is
    /// <see cref="ProviderPath.Root"/> for "health", which takes no path of its own.</summary>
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

        if (!_objects.TryGetValue(path.Value, out var data))
        {
            return Task.FromResult<ObjectInfo?>(null);
        }

        return Task.FromResult<ObjectInfo?>(ToObjectInfo(path, data));
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        Record($"list {prefix}");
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

        return new PutResult(MakeRef(path), data.Length, md5, null, ProviderHash, $"\"{md5}\"", ProviderHashKindOnPut);
    }

    public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
        throw new NotSupportedException("Resumable uploads arrive in M3; not exercised by M1 services.");

    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
        throw new NotSupportedException("Resumable uploads arrive in M3; not exercised by M1 services.");

    public Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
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

        return Task.FromResult(MakeRef(to));
    }

    public Task<ProviderRef> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var from = PathFromRef(@ref);
        Record($"copy {from} -> {to}");
        CheckThrow("copy", from);

        if (!_objects.TryGetValue(from.Value, out var data))
        {
            throw new StorageNotFoundException("fake", $"'{from}' not found.");
        }

        _objects[to.Value] = (byte[])data.Clone();
        _modified[to.Value] = _modified.GetValueOrDefault(from.Value);
        _md5[to.Value] = _md5.GetValueOrDefault(from.Value);
        _contentType[to.Value] = _contentType.GetValueOrDefault(from.Value);

        return Task.FromResult(MakeRef(to));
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
        return new ObjectInfo(path, MakeRef(path), false, data.Length, _modified.GetValueOrDefault(path.Value), md5, null, null, md5 is null ? null : $"\"{md5}\"");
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

    private static ProviderRef MakeRef(ProviderPath path) => new(path.Value);

    private static ProviderPath PathFromRef(ProviderRef @ref) => ProviderPath.Parse(@ref.Json);
}
