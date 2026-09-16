namespace Psps.Core.Streams;

/// <summary>A fixed-length read-only window over a longer stream that it does NOT own: it yields at most
/// <paramref name="length"/> bytes and then reports end-of-stream, and disposing it leaves the underlying
/// stream open.
///
/// <para>That is what lets a multipart transfer hand one part at a time to
/// <see cref="Psps.Core.Abstractions.Storage.IUploadSession.WritePartAsync"/> while a SINGLE hashing read of
/// the source runs from the first part to the last (DS §6.2: parts are forwarded and hashed strictly in
/// order). An adapter is entitled to dispose the content stream it was handed — the S3 SDK wraps and disposes
/// request bodies — and disposing the real source halfway through would abandon the transfer, so the window
/// swallows it.</para></summary>
public sealed class PartWindowStream(Stream inner, long length) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var remaining = length - _read;
        if (remaining <= 0)
        {
            return 0;
        }

        var slice = buffer.Length > remaining ? buffer[..(int)remaining] : buffer;
        var read = await inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
        _read += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        var remaining = length - _read;
        if (remaining <= 0)
        {
            return 0;
        }

        var read = inner.Read(buffer, offset, (int)Math.Min(count, remaining));
        _read += read;
        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Deliberately does nothing: the window borrows the stream, it does not own it.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
    }
}
