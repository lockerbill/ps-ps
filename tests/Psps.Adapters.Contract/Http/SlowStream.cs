namespace Psps.Adapters.Contract.Http;

/// <summary>A readable stream that waits <paramref name="delay"/> before every read, honouring the token it
/// is read with. It stands in for a body that takes longer than an attempt timeout to move — a large
/// download or upload on a slow line — so a test can prove the timeout does NOT cover the body: if the read
/// were tied to the timed token, the wait would be cancelled.</summary>
internal sealed class SlowStream(byte[] data, TimeSpan delay, bool firstReadOnly = false) : Stream
{
    private int _position;
    private bool _waited;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!firstReadOnly || !_waited)
        {
            _waited = true;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        var count = Math.Min(buffer.Length, data.Length - _position);
        data.AsSpan(_position, count).CopyTo(buffer.Span);
        _position += count;
        return count;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
