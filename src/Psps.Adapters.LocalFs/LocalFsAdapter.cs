using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.LocalFs;

/// <summary>Storage adapter over a directory on the local filesystem (DS §7.1). Files are stored
/// as-is, mirroring the virtual tree under <c>&lt;path&gt;/&lt;root&gt;</c> (root defaults to
/// "ps-ps").</summary>
internal sealed class LocalFsAdapter : IStorageAdapter
{
    private const string Provider = "localfs";
    private const int BufferSize = 81920; // 80 KiB, per DS §6.2/§7.1.

    private readonly string _root;
    private readonly string _rootPrefix;
    private readonly long? _capacityBytes;
    private readonly bool _caseSensitive;
    private readonly long _usedBytesCacheTicks;
    private readonly Lock _usedBytesGate = new();
    private bool _usedBytesCacheValid;
    private long _usedBytesCachedAt;
    private long _usedBytesCached;

    public LocalFsAdapter(string root, long? capacityBytes, bool caseSensitive, int usedBytesCacheSeconds = LocalFsConfig.DefaultUsedBytesCacheSeconds)
    {
        _root = root;
        _rootPrefix = PathContainment.RootPrefix(root);
        _capacityBytes = capacityBytes;
        _caseSensitive = caseSensitive;
        _usedBytesCacheTicks = Math.Max(0, usedBytesCacheSeconds) * 1000L;

        Capabilities = AdapterCapabilities.ServerSideMove
            | AdapterCapabilities.ServerSideCopy
            | AdapterCapabilities.ReportsQuota
            | AdapterCapabilities.RangeRead
            | AdapterCapabilities.PreservesMtime
            | (caseSensitive ? AdapterCapabilities.CaseSensitive : AdapterCapabilities.None);
    }

    public AdapterCapabilities Capabilities { get; }

    public Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            Directory.CreateDirectory(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new HealthResult(false, ex.Message, null));
        }

        var quota = ComputeQuota();
        return Task.FromResult(new HealthResult(true, null, quota));
    }

    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ComputeQuota());
    }

    public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var osPath = ToOsPath(path);

        return Task.FromResult(LocalFsErrors.Wrap<ObjectInfo?>(() =>
        {
            if (File.Exists(osPath))
            {
                var info = new FileInfo(osPath);
                var resolved = ResolveStoredSpelling(path, osPath);
                // No hash: stat does not read the file, so there is no provider hash and no kind to name.
                return new ObjectInfo(resolved, LocalFsProviderRef.ToRef(resolved), false, info.Length, info.LastWriteTimeUtc, null, null, null, null);
            }

            if (Directory.Exists(osPath))
            {
                var resolved = ResolveStoredSpelling(path, osPath);
                return new ObjectInfo(resolved, LocalFsProviderRef.ToRef(resolved), true, 0, null, null, null, null, null);
            }

            return null;
        }));
    }

    /// <summary>DS §5: on a case-insensitive host filesystem, <c>File.Exists</c>/<c>Directory.Exists</c> match
    /// regardless of case, but <paramref name="path"/> is only the spelling the CALLER asked for — the object
    /// itself may be stored under different case. Reports the spelling the filesystem actually holds, which is
    /// what <c>UploadPreparer</c>'s case-only-sibling guard (DS §7.5) compares against. A no-op — and no extra
    /// I/O — on a case-sensitive filesystem, where the two can never differ.</summary>
    private ProviderPath ResolveStoredSpelling(ProviderPath requested, string osPath)
    {
        if (_caseSensitive || requested.IsRoot)
        {
            // The root has no parent to enumerate WITHIN the partition — Path.GetDirectoryName(osPath) for
            // the root itself yields the directory ABOVE _root, which PathContainment exists to keep this
            // adapter out of. There is also no sibling to collide with at the root, so there is nothing to
            // resolve: the requested spelling is already the only one that can exist.
            return requested;
        }

        var parent = Path.GetDirectoryName(osPath);
        var requestedName = Path.GetFileName(osPath);
        if (parent is null)
        {
            return requested;
        }

        // A plain enumeration plus an explicit comparison, not Directory.GetFileSystemEntries(parent,
        // requestedName): a name is free to contain '*' or '?' (PathRules.ValidateName allows them), which
        // that overload treats as glob wildcards rather than literal characters.
        var match = LocalFsErrors
            .Wrap(() => Directory.EnumerateFileSystemEntries(parent))
            .Select(Path.GetFileName)
            .FirstOrDefault(name => string.Equals(name, requestedName, StringComparison.OrdinalIgnoreCase));

        return match is null || string.Equals(match, requestedName, StringComparison.Ordinal)
            ? requested
            : requested.Parent.Combine(match);
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        var osPath = ToOsPath(prefix);
        if (!Directory.Exists(osPath))
        {
            yield break;
        }

        await foreach (var entry in ListDirectoryAsync(prefix, osPath, recursive, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = LocalFsProviderRef.FromRef(@ref);
        var osPath = ToOsPath(path);

        if (!File.Exists(osPath))
        {
            throw new StorageNotFoundException(Provider, $"'{path}' was not found.");
        }

        var fileStream = LocalFsErrors.Wrap(() =>
            new FileStream(osPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan));

        if (range is null)
        {
            return fileStream;
        }

        var start = range.Value.Start;
        var length = fileStream.Length;

        if (start < 0 || start >= length)
        {
            await fileStream.DisposeAsync().ConfigureAwait(false);
            throw new StorageException(Provider, $"range start {start} is out of bounds for length {length}.");
        }

        var end = range.Value.End ?? length - 1;
        var count = end - start + 1;

        fileStream.Seek(start, SeekOrigin.Begin);
        return new BoundedReadStream(fileStream, count);
    }

    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        var osPath = ToOsPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(osPath) ?? _root);

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long written = 0;

        try
        {
            await using (var fileStream = LocalFsErrors.Wrap(() =>
                new FileStream(osPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan)))
            {
                var buffer = new byte[BufferSize];
                int read;

                // content.ReadAsync is the caller's stream (e.g. the HTTP request body, per Core's
                // pipeline); its faults (client disconnect, upstream timeout) are not localfs
                // filesystem errors and must propagate unchanged rather than being relabelled as a
                // StorageException. Only the FileStream write below is a filesystem operation.
                while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    md5.AppendData(buffer.AsSpan(0, read));
                    await LocalFsErrors.WrapAsync(async () =>
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        return true;
                    }).ConfigureAwait(false);
                    written += read;
                }
            }
        }
        catch
        {
            TryDelete(osPath);
            throw;
        }

        if (written != length)
        {
            TryDelete(osPath);
            throw new StorageException(Provider, $"short write: expected {length} got {written}");
        }

        if (options.Mtime is { } mtime)
        {
            File.SetLastWriteTimeUtc(osPath, mtime.UtcDateTime);
        }

        var md5Hex = Convert.ToHexStringLower(md5.GetHashAndReset());
        return new PutResult(LocalFsProviderRef.ToRef(path), written, md5Hex, null, md5Hex, $"\"{md5Hex}\"", ProviderHashKind: "md5");
    }

    public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var osPath = ToOsPath(path);
        IUploadSession session = LocalFsErrors.Wrap(() => LocalFsUploadSession.Begin(osPath, path));
        return Task.FromResult(session);
    }

    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(serializedState);
        ct.ThrowIfCancellationRequested();

        var state = LocalFsUploadSession.ParseState(serializedState);
        var path = ProviderPath.Parse(state.Path);
        var osPath = ToOsPath(path);

        IUploadSession session = LocalFsErrors.Wrap(() => LocalFsUploadSession.Resume(osPath, path, state.Bytes, state.NextPart, state.Md5!));
        return Task.FromResult(session);
    }

    /// <summary>A rename never touches the bytes, so the provider hash is unchanged and the result
    /// reports none (see <see cref="IStorageAdapter.MoveAsync"/>).</summary>
    public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var from = LocalFsProviderRef.FromRef(@ref);
        var fromOsPath = ToOsPath(from);
        var toOsPath = ToOsPath(to);

        if (!File.Exists(fromOsPath))
        {
            throw new StorageNotFoundException(Provider, $"'{from}' was not found.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(toOsPath) ?? _root);
        LocalFsErrors.Wrap(() => File.Move(fromOsPath, toOsPath, overwrite: true));

        return Task.FromResult(new TransferResult(LocalFsProviderRef.ToRef(to)));
    }

    /// <inheritdoc cref="MoveAsync"/>
    public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var from = LocalFsProviderRef.FromRef(@ref);
        var fromOsPath = ToOsPath(from);
        var toOsPath = ToOsPath(to);

        if (!File.Exists(fromOsPath))
        {
            throw new StorageNotFoundException(Provider, $"'{from}' was not found.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(toOsPath) ?? _root);
        LocalFsErrors.Wrap(() => File.Copy(fromOsPath, toOsPath, overwrite: true));

        return Task.FromResult(new TransferResult(LocalFsProviderRef.ToRef(to)));
    }

    public Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = LocalFsProviderRef.FromRef(@ref);
        var osPath = ToOsPath(path);

        if (File.Exists(osPath))
        {
            LocalFsErrors.Wrap(() => File.Delete(osPath));
        }
        else if (Directory.Exists(osPath))
        {
            // Non-recursive: a non-empty directory throws IOException, translated to StorageException.
            LocalFsErrors.Wrap(() => Directory.Delete(osPath, recursive: false));
        }

        return Task.CompletedTask; // missing is success (idempotent, DS §5).
    }

    public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var osPath = ToOsPath(folder);
        LocalFsErrors.Wrap(() => Directory.CreateDirectory(osPath)); // idempotent and thread-safe.
        return Task.CompletedTask;
    }

    public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var osPath = ToOsPath(folder);

        if (Directory.Exists(osPath))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(osPath).Any())
                {
                    Directory.Delete(osPath, recursive: false);
                }
            }
            catch (IOException)
            {
                // Non-empty (race) or otherwise busy: never throws, per DS §5.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Maps a <see cref="ProviderPath"/> onto an OS path under <see cref="_root"/>. Defensive
    /// only: <see cref="ProviderPath.Parse"/> already rejects ".." segments before Core ever calls the
    /// adapter, but a raw <c>new ProviderPath(...)</c> can bypass that. Segment checks are not enough on
    /// their own — a drive-rooted segment such as <c>C:evil.txt</c> makes <see cref="Path.Combine(string,
    /// string)"/> discard the root — so the combined path is re-checked against the root (see
    /// <see cref="PathContainment"/>).</summary>
    private string ToOsPath(ProviderPath path)
    {
        var osPath = _root;

        foreach (var segment in path.Segments)
        {
            if (segment == ".." || segment.Contains(Path.DirectorySeparatorChar) || segment.Contains(Path.AltDirectorySeparatorChar))
            {
                throw new StorageException(Provider, $"invalid path segment '{segment}'.");
            }

            PathContainment.RequireStorableSegment(segment);
            osPath = Path.Combine(osPath, segment);
        }

        PathContainment.RequireInsideRoot(osPath, _rootPrefix);
        return osPath;
    }

    private QuotaInfo ComputeQuota()
    {
        var used = UsedBytes();
        var capacity = _capacityBytes;

        if (capacity is null)
        {
            try
            {
                capacity = new DriveInfo(_root).AvailableFreeSpace + used;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                capacity = null;
            }
        }

        return new QuotaInfo(capacity, used);
    }

    /// <summary>Used bytes, cached for <c>usedBytesCacheSeconds</c> (config; 60 s by default). The walk is
    /// O(files in the partition) and quota is read on every placement decision and every health check, so an
    /// uncached walk would dominate both. The cached value is only ever a lower bound between refreshes;
    /// authoritative accounting is <c>partitions.used_bytes</c> in the index, not this. A TTL of 0 disables
    /// the cache (used by tests).</summary>
    private long UsedBytes()
    {
        var now = Environment.TickCount64;

        lock (_usedBytesGate)
        {
            if (_usedBytesCacheValid && _usedBytesCacheTicks > 0 && now - _usedBytesCachedAt < _usedBytesCacheTicks)
            {
                return _usedBytesCached;
            }

            _usedBytesCached = ComputeUsedBytes(_root);
            _usedBytesCachedAt = now;
            _usedBytesCacheValid = true;
            return _usedBytesCached;
        }
    }

    private static long ComputeUsedBytes(string root)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return total;
    }

    private static async IAsyncEnumerable<ObjectInfo> ListDirectoryAsync(ProviderPath dirPath, string osDir, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        var entries = LocalFsErrors.Wrap(() =>
        {
            var found = Directory.EnumerateFileSystemEntries(osDir).ToArray();
            Array.Sort(found, StringComparer.Ordinal);
            return found;
        });

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            var childPath = dirPath.Combine(name);
            var isFolder = Directory.Exists(entry);

            if (isFolder)
            {
                yield return new ObjectInfo(childPath, LocalFsProviderRef.ToRef(childPath), true, 0, null, null, null, null, null);

                if (recursive)
                {
                    await foreach (var child in ListDirectoryAsync(childPath, entry, true, ct).ConfigureAwait(false))
                    {
                        yield return child;
                    }
                }
            }
            else
            {
                var info = new FileInfo(entry);
                yield return new ObjectInfo(childPath, LocalFsProviderRef.ToRef(childPath), false, info.Length, info.LastWriteTimeUtc, null, null, null, null);
            }
        }
    }

    private static void TryDelete(string osPath)
    {
        try
        {
            File.Delete(osPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
