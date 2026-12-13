using System.Security.Cryptography;

namespace Psps.Core.Streams;

/// <summary>Read-through stream that incrementally hashes everything read from <paramref name="inner"/>.
/// After EOF, <see cref="Sha256Hex"/>/<see cref="Md5Hex"/> (lowercase) and <see cref="BytesRead"/> are available
/// (DS §6.2: a blob's SHA-256 is only ever computed this way, on the bytes as forwarded).</summary>
public sealed class HashingStream(Stream inner) : Stream
{
    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private bool _completed;
    private string? _sha256Hex;
    private string? _md5Hex;

    public long BytesRead { get; private set; }

    public string Sha256Hex => _sha256Hex ?? throw new InvalidOperationException("Stream has not reached EOF yet.");

    public string Md5Hex => _md5Hex ?? throw new InvalidOperationException("Stream has not reached EOF yet.");

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        Observe(buffer.AsSpan(offset, read), read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        Observe(buffer[..read], read);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Observe(buffer.AsSpan(offset, read), read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Observe(buffer.Span[..read], read);
        return read;
    }

    public override void Flush()
    {
        // Read-only wrapper: nothing to flush.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sha256.Dispose();
            _md5.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Observe(ReadOnlySpan<byte> data, int read)
    {
        if (read > 0)
        {
            _sha256.AppendData(data);
            _md5.AppendData(data);
            BytesRead += read;
        }
        else
        {
            Complete();
        }
    }

    private void Complete()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _sha256Hex = Convert.ToHexStringLower(_sha256.GetHashAndReset());
        _md5Hex = Convert.ToHexStringLower(_md5.GetHashAndReset());
    }
}
