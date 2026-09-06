using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.LocalFs;

/// <summary>Upload session that writes are appended directly to the final path (no separate temp
/// file — Core already chose a temp name via <c>.psps-upload-*</c>, per DS §6). Parts are forwarded
/// strictly in order and fed into a running <see cref="IncrementalMd5"/> as they arrive, so
/// <see cref="CompleteAsync"/> never re-reads the file: the serialised session state (DS §6.2, §7.1)
/// carries the exported MD5 state across process restarts.</summary>
internal sealed class LocalFsUploadSession : IUploadSession
{
    private const int BufferSize = 81920;
    private const int StateVersion = 1;

    private readonly string _osPath;
    private readonly ProviderPath _path;
    private FileStream? _fileStream;
    private IncrementalMd5 _md5;
    private bool _finished;

    private LocalFsUploadSession(string osPath, ProviderPath path, FileStream fileStream, long bytesAccepted, int nextPartNumber, IncrementalMd5 md5)
    {
        _osPath = osPath;
        _path = path;
        _fileStream = fileStream;
        _md5 = md5;
        BytesAccepted = bytesAccepted;
        NextPartNumber = nextPartNumber;
    }

    public long BytesAccepted { get; private set; }

    public int NextPartNumber { get; private set; }

    public bool SupportsUnorderedParts => false;

    public static LocalFsUploadSession Begin(string osPath, ProviderPath path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(osPath) ?? Path.GetPathRoot(osPath) ?? osPath);
        var fileStream = new FileStream(osPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return new LocalFsUploadSession(osPath, path, fileStream, 0, 1, new IncrementalMd5());
    }

    /// <summary>Re-opens the file for append and validates the resumed state against it. The file may be
    /// LONGER than <paramref name="bytesAccepted"/> — that is ADR-0017's crash window, a part that reached
    /// the provider before the transaction recording it committed — and the caller straightens it out with
    /// <see cref="RewindAsync"/>. A file SHORTER than the recorded state is unrecoverable: the running MD5
    /// already covers bytes the file no longer has, so resuming would corrupt the hash. The exported MD5
    /// state must also import cleanly.</summary>
    public static LocalFsUploadSession Resume(string osPath, ProviderPath path, long bytesAccepted, int nextPartNumber, string md5Base64)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(osPath) ?? Path.GetPathRoot(osPath) ?? osPath);
        var fileStream = new FileStream(osPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (fileStream.Length < bytesAccepted)
        {
            fileStream.Dispose();
            throw new StorageException("localfs", "upload state does not match the file");
        }

        IncrementalMd5 md5;
        try
        {
            md5 = IncrementalMd5.Import(Convert.FromBase64String(md5Base64));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            fileStream.Dispose();
            throw new StorageException("localfs", "invalid upload session state.", inner: ex);
        }

        fileStream.Seek(0, SeekOrigin.End);
        return new LocalFsUploadSession(osPath, path, fileStream, bytesAccepted, nextPartNumber, md5);
    }

    public static SessionState ParseState(string serialized)
    {
        SessionState? state;
        try
        {
            state = JsonSerializer.Deserialize<SessionState>(serialized);
        }
        catch (JsonException ex)
        {
            throw new StorageException("localfs", "invalid upload session state.", inner: ex);
        }

        if (state is null || string.IsNullOrEmpty(state.Path) || string.IsNullOrEmpty(state.Md5))
        {
            throw new StorageException("localfs", "invalid upload session state.");
        }

        return state;
    }

    /// <summary>Reads <paramref name="content"/> to a genuine zero-length (EOF) read rather than
    /// stopping once <paramref name="length"/> bytes have been seen — per the <see cref="IUploadSession"/>
    /// contract (M1.9), a content stream shorter or longer than <paramref name="length"/> must be
    /// detected, not silently truncated or left unread. A failed part (a content-stream fault, a
    /// filesystem error, or a length mismatch) never aborts the whole upload: the file and the MD5
    /// state are rolled back to where they were before this part started, so the same part number can
    /// be retried.</summary>
    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureOpen();

        if (partNumber != NextPartNumber)
        {
            throw new StorageException("localfs", $"expected part {NextPartNumber} but got {partNumber}.");
        }

        var preLength = _fileStream!.Length;
        var workingMd5 = _md5.Clone();
        long written = 0;

        try
        {
            var buffer = new byte[BufferSize];
            int read;

            // content.ReadAsync is the caller's stream; its faults must propagate unchanged, not be
            // relabelled as a localfs StorageException — only the FileStream write below is a
            // filesystem operation and is the only thing wrapped.
            while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                workingMd5.Append(buffer.AsSpan(0, read));
                await LocalFsErrors.WrapAsync(async () =>
                {
                    await _fileStream!.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
                written += read;
            }
        }
        catch
        {
            TruncateBack(preLength);
            throw;
        }

        if (written != length)
        {
            TruncateBack(preLength);
            throw new StorageException("localfs", $"part length mismatch: expected {length} got {written}.");
        }

        _md5 = workingMd5;
        BytesAccepted += written;
        NextPartNumber++;
        return new PartResult(partNumber, written, null);
    }

    /// <summary>Truncates the file back to <paramref name="bytesAccepted"/> (ADR-0017). The MD5 state is
    /// never rewound and never needs to be: the serialised state carries the digest as of the last
    /// <see cref="Serialize"/>, and Core serialises in the same transaction that records the part, so the
    /// imported MD5 is exactly at <paramref name="bytesAccepted"/> — this only drops bytes written after
    /// that point.</summary>
    public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesAccepted);
        EnsureOpen();
        ct.ThrowIfCancellationRequested();

        if (bytesAccepted > _fileStream!.Length)
        {
            throw new StorageException("localfs", "upload state is ahead of the file");
        }

        LocalFsErrors.Wrap(() =>
        {
            _fileStream!.SetLength(bytesAccepted);
            _fileStream.Position = bytesAccepted;
        });

        BytesAccepted = bytesAccepted;
        NextPartNumber = nextPartNumber;
        return Task.CompletedTask;
    }

    public Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();
        ct.ThrowIfCancellationRequested();

        return LocalFsErrors.WrapAsync(async () =>
        {
            await _fileStream!.DisposeAsync().ConfigureAwait(false);
            _fileStream = null;
            _finished = true;

            var md5Hex = Convert.ToHexStringLower(_md5.Finish());
            return new PutResult(LocalFsProviderRef.ToRef(_path), BytesAccepted, md5Hex, null, md5Hex, $"\"{md5Hex}\"", ProviderHashKind: "md5");
        });
    }

    public async Task AbortAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await AbortInternalAsync().ConfigureAwait(false);
    }

    public string Serialize() =>
        JsonSerializer.Serialize(new SessionState(StateVersion, _path.Value, BytesAccepted, NextPartNumber, Convert.ToBase64String(_md5.Export())));

    public async ValueTask DisposeAsync()
    {
        if (_fileStream is not null)
        {
            await _fileStream.DisposeAsync().ConfigureAwait(false);
            _fileStream = null;
        }
    }

    /// <summary>Rolls the file (and, by discarding <paramref name="preLength"/>'s caller-side MD5 clone,
    /// the hash) back to the state before the part that just failed, so the session stays usable for a
    /// retry of the same part number.</summary>
    private void TruncateBack(long preLength)
    {
        _fileStream!.SetLength(preLength);
        _fileStream.Position = preLength;
    }

    /// <summary>Closes the file handle (if open), deletes whatever was written so far, and marks the
    /// session finished. Used by <see cref="AbortAsync"/> — a part-level failure no longer goes through
    /// here (see <see cref="TruncateBack"/>): only an explicit abort discards the object.</summary>
    private async Task AbortInternalAsync()
    {
        if (_fileStream is not null)
        {
            await _fileStream.DisposeAsync().ConfigureAwait(false);
            _fileStream = null;
        }

        TryDelete(_osPath);
        _finished = true;
    }

    private void EnsureOpen()
    {
        if (_finished || _fileStream is null)
        {
            throw new StorageException("localfs", "upload session is already completed or aborted.");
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

    internal sealed record SessionState(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("nextPart")] int NextPart,
        [property: JsonPropertyName("md5")] string? Md5);
}
