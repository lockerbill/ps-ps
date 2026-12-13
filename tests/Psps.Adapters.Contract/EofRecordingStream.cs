namespace Psps.Adapters.Contract;

/// <summary>A read-only stream over a byte array that records whether the caller ever read past the end,
/// i.e. whether a read returned 0. Core's hashing stream finalises the blob's SHA-256/MD5 on exactly that
/// read (DS §6.1), so every adapter must reach it — see <see cref="Psps.Core.Abstractions.Storage.IStorageAdapter.PutAsync"/>.</summary>
internal sealed class EofRecordingStream(byte[] data) : Stream
{
    private int _position;

    public bool ReadToEof { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => data.Length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var remaining = data.Length - _position;
        if (remaining <= 0)
        {
            ReadToEof = true;
            return 0;
        }

        var count = Math.Min(remaining, buffer.Length);
        data.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Task.FromResult(Read(buffer.AsSpan(offset, count)));
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
