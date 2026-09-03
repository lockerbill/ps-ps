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

    public IReadOnlyDictionary<string, byte[]> Objects => _objects;

    public AdapterCapabilities Capabilities { get; set; } =
        AdapterCapabilities.ServerSideMove | AdapterCapabilities.ServerSideCopy | AdapterCapabilities.ReportsQuota |
        AdapterCapabilities.RangeRead | AdapterCapabilities.ProviderMd5;

    public bool Disposed { get; private set; }

    public long? CapacityBytes { get; set; }

    public bool HealthOk { get; set; } = true;

    public string? HealthError { get; set; }

    /// <summary>Return a non-null exception to make the named operation ("stat"|"read"|"put"|"move"|"copy"|
    /// "delete"|"ensure-folder"|"delete-folder-if-empty") throw for the given path.</summary>
    public Func<string, ProviderPath, Exception?>? ThrowOn { get; set; }

    public Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        Calls.Add("health");
        return Task.FromResult(new HealthResult(HealthOk, HealthError, new QuotaInfo(CapacityBytes, TotalBytes())));
    }

    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        Calls.Add("quota");
        return Task.FromResult(new QuotaInfo(CapacityBytes, TotalBytes()));
    }

    public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        Calls.Add($"stat {path}");
        CheckThrow("stat", path);

        if (!_objects.TryGetValue(path.Value, out var data))
        {
            return Task.FromResult<ObjectInfo?>(null);
        }

        return Task.FromResult<ObjectInfo?>(ToObjectInfo(path, data));
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        Calls.Add($"list {prefix}");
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
        Calls.Add($"read {path}");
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

        return Task.FromResult<Stream>(new MemoryStream(slice, writable: false));
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        Calls.Add($"put {path}");
        CheckThrow("put", path);

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var data = buffer.ToArray();
        var md5 = Convert.ToHexStringLower(MD5.HashData(data));

        _objects[path.Value] = data;
        _modified[path.Value] = options.Mtime ?? DateTimeOffset.UtcNow;
        _contentType[path.Value] = options.ContentType;
        _md5[path.Value] = md5;

        return new PutResult(MakeRef(path), data.Length, md5, null, null, $"\"{md5}\"");
    }

    public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
        throw new NotSupportedException("Resumable uploads arrive in M3; not exercised by M1 services.");

    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
        throw new NotSupportedException("Resumable uploads arrive in M3; not exercised by M1 services.");

    public Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var from = PathFromRef(@ref);
        Calls.Add($"move {from} -> {to}");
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
        Calls.Add($"copy {from} -> {to}");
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
        Calls.Add($"delete {path}");
        CheckThrow("delete", path);

        _objects.Remove(path.Value);
        _modified.Remove(path.Value);
        _md5.Remove(path.Value);
        _contentType.Remove(path.Value);

        return Task.CompletedTask;
    }

    public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        Calls.Add($"ensure-folder {folder}");
        CheckThrow("ensure-folder", folder);
        return Task.CompletedTask;
    }

    public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        Calls.Add($"delete-folder-if-empty {folder}");
        CheckThrow("delete-folder-if-empty", folder);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Calls.Add("dispose");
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
