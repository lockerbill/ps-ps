using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.LocalFs;

/// <summary>M1 upload session: writes are appended directly to the final path (no separate temp
/// file — Core already chose a temp name via <c>.psps-upload-*</c>, per DS §6). Interim for M1: parts
/// are forwarded strictly in order and <see cref="CompleteAsync"/> computes the MD5 by re-reading the
/// finished file once; M3 replaces this with incremental hash state carried across
/// <see cref="WritePartAsync"/> calls so the file is never read twice.</summary>
internal sealed class LocalFsUploadSession : IUploadSession
{
    private const int BufferSize = 81920;

    private readonly string _osPath;
    private readonly ProviderPath _path;
    private FileStream? _fileStream;
    private bool _finished;

    private LocalFsUploadSession(string osPath, ProviderPath path, FileStream fileStream, long bytesAccepted, int nextPartNumber)
    {
        _osPath = osPath;
        _path = path;
        _fileStream = fileStream;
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
        return new LocalFsUploadSession(osPath, path, fileStream, 0, 1);
    }

    public static LocalFsUploadSession Resume(string osPath, ProviderPath path, long bytesAccepted, int nextPartNumber)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(osPath) ?? Path.GetPathRoot(osPath) ?? osPath);
        var fileStream = new FileStream(osPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        fileStream.Seek(0, SeekOrigin.End);
        return new LocalFsUploadSession(osPath, path, fileStream, bytesAccepted, nextPartNumber);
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

        if (state is null || string.IsNullOrEmpty(state.Path))
        {
            throw new StorageException("localfs", "invalid upload session state.");
        }

        return state;
    }

    public async Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureOpen();

        if (partNumber != NextPartNumber)
        {
            throw new StorageException("localfs", $"expected part {NextPartNumber} but got {partNumber}.");
        }

        long written;
        try
        {
            written = await CopyPartAsync(content, length, ct).ConfigureAwait(false);
        }
        catch
        {
            await AbortInternalAsync().ConfigureAwait(false);
            throw;
        }

        if (written != length)
        {
            await AbortInternalAsync().ConfigureAwait(false);
            throw new StorageException("localfs", $"short write: expected {length} got {written}.");
        }

        BytesAccepted += written;
        NextPartNumber++;
        return new PartResult(partNumber, written, null);
    }

    public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();

        await _fileStream!.DisposeAsync().ConfigureAwait(false);
        _fileStream = null;
        _finished = true;

        var (length, md5Hex) = await LocalFsErrors.WrapAsync(() => ReadBackAsync(ct)).ConfigureAwait(false);
        return new PutResult(LocalFsProviderRef.ToRef(_path), length, md5Hex, null, md5Hex, $"\"{md5Hex}\"", ProviderHashKind: "md5");
    }

    public async Task AbortAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await AbortInternalAsync().ConfigureAwait(false);
    }

    public string Serialize() =>
        JsonSerializer.Serialize(new SessionState(_path.Value, BytesAccepted, NextPartNumber));

    public async ValueTask DisposeAsync()
    {
        if (_fileStream is not null)
        {
            await _fileStream.DisposeAsync().ConfigureAwait(false);
            _fileStream = null;
        }
    }

    private async Task<long> CopyPartAsync(Stream content, long length, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        long written = 0;

        while (written < length)
        {
            var toRead = (int)Math.Min(buffer.Length, length - written);

            // content.ReadAsync is the caller's stream; its faults must propagate unchanged, not be
            // relabelled as a localfs StorageException — only the FileStream write below is a
            // filesystem operation and is the only thing wrapped.
            var read = await content.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await LocalFsErrors.WrapAsync(async () =>
            {
                await _fileStream!.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            written += read;
        }

        return written;
    }

    /// <summary>Closes the file handle (if open), deletes whatever was written so far, and marks the
    /// session finished. Shared by <see cref="AbortAsync"/> and the failure paths of
    /// <see cref="WritePartAsync"/> (content-stream fault or short write) so a broken part never
    /// leaves a corrupt temp file behind.</summary>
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

    private async Task<(long Length, string Md5Hex)> ReadBackAsync(CancellationToken ct)
    {
        await using var stream = new FileStream(_osPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await MD5.HashDataAsync(stream, ct).ConfigureAwait(false);
        return (stream.Length, Convert.ToHexStringLower(hash));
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
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("nextPart")] int NextPart);
}
