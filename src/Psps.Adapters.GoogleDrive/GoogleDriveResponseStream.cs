namespace Psps.Adapters.GoogleDrive;

/// <summary>The stream <see cref="GoogleDriveAdapter.OpenReadAsync"/> hands back: the <c>alt=media</c>
/// response body, whose disposal also disposes the <see cref="HttpResponseMessage"/> that owns the
/// underlying connection. Without that, a caller doing the obvious
/// <c>await using var s = await OpenReadAsync(...)</c> would leak a connection per read and eventually stall
/// on the handler's connection pool.</summary>
internal sealed class GoogleDriveResponseStream(HttpResponseMessage response, Stream body) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>Not supported, like <see cref="Position"/> and <see cref="Seek"/>: <see cref="CanSeek"/> is
    /// false, and <see cref="Stream"/>'s contract says a non-seekable stream throws here. Drive does report a
    /// <c>Content-Length</c>, but answering with it would let a caller believe the stream is measurable and
    /// then reposition-able; Core learns an object's length from <c>StatAsync</c>, and a ranged read's length
    /// is the range the caller asked for.</summary>
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return body.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer) => body.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return body.ReadAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        body.ReadAsync(buffer, cancellationToken);

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            body.Dispose();
            response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await body.DisposeAsync().ConfigureAwait(false);
        response.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
