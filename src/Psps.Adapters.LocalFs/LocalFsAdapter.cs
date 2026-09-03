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
    private readonly long? _capacityBytes;

    public LocalFsAdapter(string root, long? capacityBytes, bool caseSensitive)
    {
        _root = root;
        _capacityBytes = capacityBytes;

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
                return new ObjectInfo(path, LocalFsProviderRef.ToRef(path), false, info.Length, info.LastWriteTimeUtc, null, null, null, null);
            }

            if (Directory.Exists(osPath))
            {
                return new ObjectInfo(path, LocalFsProviderRef.ToRef(path), true, 0, null, null, null, null, null);
            }

            return null;
        }));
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
        return new PutResult(LocalFsProviderRef.ToRef(path), written, md5Hex, null, md5Hex, $"\"{md5Hex}\"");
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

        IUploadSession session = LocalFsErrors.Wrap(() => LocalFsUploadSession.Resume(osPath, path, state.Bytes, state.NextPart));
        return Task.FromResult(session);
    }

    public Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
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

        return Task.FromResult(LocalFsProviderRef.ToRef(to));
    }

    public Task<ProviderRef> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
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

        return Task.FromResult(LocalFsProviderRef.ToRef(to));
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
    /// adapter, but a raw <c>new ProviderPath(...)</c> can bypass that.</summary>
    private string ToOsPath(ProviderPath path)
    {
        var osPath = _root;

        foreach (var segment in path.Segments)
        {
            if (segment == ".." || segment.Contains(Path.DirectorySeparatorChar) || segment.Contains(Path.AltDirectorySeparatorChar))
            {
                throw new StorageException(Provider, $"invalid path segment '{segment}'.");
            }

            osPath = Path.Combine(osPath, segment);
        }

        return osPath;
    }

    private QuotaInfo ComputeQuota()
    {
        var used = ComputeUsedBytes(_root);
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
