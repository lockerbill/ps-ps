namespace Psps.Adapters.Dropbox;

/// <summary>The stream <see cref="DropboxAdapter.OpenReadAsync"/> hands back: a <c>files/download</c> body
/// whose disposal also disposes the <see cref="HttpResponseMessage"/> it came from. Without that, a caller
/// doing the obvious <c>await using var s = await OpenReadAsync(...)</c> would leak a connection per read and
/// eventually stall on the handler's connection pool. Unlike OneDrive's there is only ever ONE response:
/// Dropbox serves the bytes itself rather than redirecting.</summary>
internal sealed class DropboxResponseStream(Stream body, HttpResponseMessage response) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>Not supported, like <see cref="Position"/>: <see cref="CanSeek"/> is false, and Core learns
    /// an object's length from <c>StatAsync</c>, not from a download.</summary>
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
