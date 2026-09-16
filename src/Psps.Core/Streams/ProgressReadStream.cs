namespace Psps.Core.Streams;

/// <summary>A read-only, forward-only wrapper that reports every byte it yields to an
/// <see cref="IProgress{T}"/>, as an INCREMENT rather than a running total — a caller moving many blobs
/// (a drain, a rebalance) adds them all into one counter, and a caller moving one just sums them.
///
/// <para>The report is always the bytes the inner stream actually returned, never the size of the buffer, so
/// a job's <c>bytesDone</c> can never run ahead of what has really been transferred.</para>
///
/// <para><see cref="IProgress{T}.Report"/> must not block: it is called on the transfer's own read path,
/// once per read.</para></summary>
public sealed class ProgressReadStream(Stream inner, IProgress<long> progress) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            progress.Report(read);
        }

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

        var read = inner.Read(buffer, offset, count);
        if (read > 0)
        {
            progress.Report(read);
        }

        return read;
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
}
