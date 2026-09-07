using Amazon.S3.Model;

namespace Psps.Adapters.S3;

/// <summary>The stream <see cref="S3Adapter.OpenReadAsync"/> hands back: the SDK's response stream, whose
/// disposal also disposes the <see cref="GetObjectResponse"/> that owns the underlying HTTP connection.
/// Without that, a caller doing the obvious <c>await using var s = await OpenReadAsync(...)</c> would leak a
/// connection per read and eventually stall on the SDK's connection pool.</summary>
internal sealed class S3ResponseStream(GetObjectResponse response) : Stream
{
    private readonly Stream _inner = response.ResponseStream;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>Not supported, like <see cref="Position"/> and <see cref="Seek"/>: <see cref="CanSeek"/>
    /// is false, and <see cref="Stream"/>'s contract says a non-seekable stream throws here. The SDK does
    /// report a <c>ContentLength</c>, but answering with it would let a caller believe the stream is
    /// measurable and then reposition-able; Core learns an object's length from <c>StatAsync</c>, and a
    /// ranged read's length is the range the caller asked for.</summary>
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return _inner.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer) => _inner.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return _inner.ReadAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(buffer, cancellationToken);

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        response.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
