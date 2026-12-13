using Psps.Core.Errors;

namespace Psps.Core.Streams;

/// <summary>Wraps a provider read stream and holds it to the length the index says the blob has: it never
/// yields more than <c>expectedLength</c> bytes, and if the provider's stream ends BEFORE that it invokes
/// <paramref name="onShortRead"/> (which flags the blob, see <c>DownloadService</c>) and throws
/// <see cref="TruncatedContentException"/> rather than quietly returning a truncated body.
///
/// <para>Only the async path reports: synchronous <see cref="Read(byte[], int, int)"/> still throws on a
/// short read but cannot await the callback, and Kestrel's <c>AllowSynchronousIO = false</c> means the HTTP
/// path never takes it.</para></summary>
public sealed class LengthCheckedReadStream(
    Stream inner,
    long expectedLength,
    Func<long, CancellationToken, Task> onShortRead) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => expectedLength;

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var remaining = expectedLength - _read;
        if (remaining <= 0)
        {
            return 0;
        }

        var slice = buffer.Length > remaining ? buffer[..(int)remaining] : buffer;
        var read = await inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);

        if (read > 0)
        {
            _read += read;
            return read;
        }

        await onShortRead(_read, cancellationToken).ConfigureAwait(false);
        throw ShortRead();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        var remaining = expectedLength - _read;
        if (remaining <= 0)
        {
            return 0;
        }

        var read = inner.Read(buffer, offset, (int)Math.Min(count, remaining));
        if (read > 0)
        {
            _read += read;
            return read;
        }

        // No callback here: flagging the blob is async work and this path must not block on it.
        throw ShortRead();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private TruncatedContentException ShortRead() =>
        new($"The provider stream ended after {_read} of {expectedLength} bytes.");
}
