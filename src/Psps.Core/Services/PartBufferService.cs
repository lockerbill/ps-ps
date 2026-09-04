using System.Globalization;
using Psps.Core.Abstractions.Index;
using Psps.Core.Options;

namespace Psps.Core.Services;

/// <summary>The bounded on-disk buffer for out-of-order upload parts (DS §6.3) — the ONLY disk buffering in
/// ps-ps. Parts that arrive ahead of the one the session must forward next are written to
/// <c>&lt;dataDir&gt;/partbuf/&lt;uploadId&gt;/&lt;partNumber&gt;</c> and forwarded later, in order.
///
/// <para>The budget (<c>upload.partBufferBytes</c>) is enforced against the PERSISTED truth — the sum of
/// <c>upload_parts.size</c> where <c>status = 'buffered'</c>, so it is still correct after a restart — plus an
/// in-memory count of the bytes currently being written but not yet recorded. Reserve and release are
/// therefore process-wide state: this is a singleton, and the reservation check is serialised so two
/// concurrent parts cannot both fit into the same remaining space. A budget of 0 disables buffering entirely
/// (strict ordering only).</para></summary>
public sealed class PartBufferService
{
    private readonly IPspsSettings _settings;
    private readonly Func<CancellationToken, Task<long>> _sumBufferedBytesAsync;
    private readonly Func<string, CancellationToken, Task<bool>> _uploadExistsAsync;
    private readonly SemaphoreSlim _budgetGate = new(1, 1);
    private long _inflightBytes;

    public PartBufferService(
        string dataDir,
        IPspsSettings settings,
        Func<CancellationToken, Task<long>> sumBufferedBytesAsync,
        Func<string, CancellationToken, Task<bool>> uploadExistsAsync)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sumBufferedBytesAsync);
        ArgumentNullException.ThrowIfNull(uploadExistsAsync);

        Root = Path.Combine(dataDir, "partbuf");
        _settings = settings;
        _sumBufferedBytesAsync = sumBufferedBytesAsync;
        _uploadExistsAsync = uploadExistsAsync;
    }

    /// <summary>Convenience overload for a caller that can hand over an <see cref="IUploadRepository"/> for
    /// the lifetime of the service. The host registers this service as a singleton over a scoped repository,
    /// so it uses the delegate constructor instead and opens a scope per query.</summary>
    public PartBufferService(string dataDir, IPspsSettings settings, IUploadRepository uploads)
        : this(
            dataDir,
            settings,
            (uploads ?? throw new ArgumentNullException(nameof(uploads))).SumBufferedBytesAsync,
            async (id, ct) => await uploads.GetByIdAsync(id, ct).ConfigureAwait(false) is not null)
    {
    }

    /// <summary><c>&lt;dataDir&gt;/partbuf</c>.</summary>
    public string Root { get; }

    /// <summary>Bytes reserved by parts currently being written (not yet recorded as <c>buffered</c>).</summary>
    public long InflightBytes => Interlocked.Read(ref _inflightBytes);

    /// <summary>Claims <paramref name="bytes"/> of the buffer budget, or returns false when it would not
    /// fit. The caller MUST <see cref="Release"/> the same amount once the part is either recorded as
    /// <c>buffered</c> (the persisted sum takes over) or abandoned.</summary>
    public async Task<bool> TryReserveAsync(long bytes, CancellationToken ct)
    {
        var budget = _settings.Current.Upload.PartBufferBytes;
        if (budget <= 0 || bytes < 0 || bytes > budget)
        {
            return false;
        }

        await _budgetGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var persisted = await _sumBufferedBytesAsync(ct).ConfigureAwait(false);
            if (persisted + Interlocked.Read(ref _inflightBytes) + bytes > budget)
            {
                return false;
            }

            Interlocked.Add(ref _inflightBytes, bytes);
            return true;
        }
        finally
        {
            _budgetGate.Release();
        }
    }

    public void Release(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        Interlocked.Add(ref _inflightBytes, -bytes);
    }

    public string PathFor(string uploadId, int partNumber)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        return Path.Combine(Root, uploadId, partNumber.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Creates (if needed) the directory <see cref="PathFor"/> writes into.</summary>
    public string CreatePathFor(string uploadId, int partNumber)
    {
        var path = PathFor(uploadId, partNumber);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    /// <summary>Best effort: a buffer file that survives is swept by <see cref="CleanOrphansAsync"/>.</summary>
    public void DeletePartFile(string uploadId, int partNumber)
    {
        try
        {
            File.Delete(PathFor(uploadId, partNumber));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Drops every buffer file for one upload (on complete and on abort, DS §6.3).</summary>
    public Task DeleteUploadFilesAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        ct.ThrowIfCancellationRequested();

        try
        {
            var directory = Path.Combine(Root, uploadId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return Task.CompletedTask;
    }

    /// <summary>Startup/periodic sweep (DS §6.3): removes the buffer directories of uploads that no longer
    /// have a row — a session aborted by a process that died, or one whose row expired.</summary>
    public async Task<int> CleanOrphansAsync(CancellationToken ct)
    {
        if (!Directory.Exists(Root))
        {
            return 0;
        }

        var removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            ct.ThrowIfCancellationRequested();

            var uploadId = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(uploadId) || await _uploadExistsAsync(uploadId, ct).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }
}
