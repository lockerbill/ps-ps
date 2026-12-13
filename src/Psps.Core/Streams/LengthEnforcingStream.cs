namespace Psps.Core.Streams;

/// <summary>Thrown when a stream's actual length doesn't match the declared Content-Length (DS §6.1).</summary>
public sealed class LengthMismatchException(long expected, long actual)
    : IOException($"Length mismatch: expected {expected} bytes, got {actual} bytes.")
{
    public long Expected { get; } = expected;

    public long Actual { get; } = actual;
}

/// <summary>Read-through stream that enforces a declared length: throws <see cref="LengthMismatchException"/>
/// at EOF if the body was short, or as soon as more bytes than declared have been read.</summary>
public sealed class LengthEnforcingStream(Stream inner, long expectedLength) : Stream
{
    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly long _expectedLength = expectedLength >= 0
        ? expectedLength
        : throw new ArgumentOutOfRangeException(nameof(expectedLength));

    private long _bytesRead;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _expectedLength;

    public override long Position
    {
        get => _bytesRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Observe(_inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Observe(_inner.Read(buffer));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Observe(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Observe(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override void Flush()
    {
        // Read-only wrapper: nothing to flush.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Observe(int read)
    {
        if (read == 0)
        {
            if (_bytesRead < _expectedLength)
            {
                throw new LengthMismatchException(_expectedLength, _bytesRead);
            }

            return 0;
        }

        _bytesRead += read;
        if (_bytesRead > _expectedLength)
        {
            throw new LengthMismatchException(_expectedLength, _bytesRead);
        }

        return read;
    }
}
