using Microsoft.Extensions.Time.Testing;

namespace Psps.Adapters.Contract.Http;

/// <summary>A readable stream that moves <paramref name="time"/> on by <paramref name="delay"/> before every
/// read (or only the first, with <paramref name="firstReadOnly"/>), then honours the token it is read with.
/// It stands in for a body that takes longer than a timeout to move — a large download or upload on a slow
/// line — without a real sleep: a timer on the same fake clock that covers the body fires inside the
/// advance, cancels the token the read was handed, and the read throws. A body nothing times is read in
/// full.</summary>
internal sealed class SlowStream(byte[] data, FakeTimeProvider time, TimeSpan delay, bool firstReadOnly = false) : Stream
{
    private int _position;
    private bool _waited;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count), CancellationToken.None);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count), cancellationToken));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span, cancellationToken));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Read(Span<byte> buffer, CancellationToken cancellationToken)
    {
        if (!firstReadOnly || !_waited)
        {
            _waited = true;
            time.Advance(delay);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var count = Math.Min(buffer.Length, data.Length - _position);
        data.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }
}
