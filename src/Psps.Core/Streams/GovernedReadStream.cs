using Psps.Core.Jobs;

namespace Psps.Core.Streams;

/// <summary>A read-only, forward-only wrapper that charges every byte it yields to a
/// <see cref="TransferGovernor"/>. Background transfers (migration, drain, rebalance) read their source
/// through this, so <c>jobs.maxBytesPerSecond</c> throttles the copy without any of them knowing how.
///
/// <para>The charge is always for the bytes the inner stream ACTUALLY returned, never the size of the
/// buffer — a provider stream fills a 1 MiB buffer with whatever a packet happened to carry, and paying for
/// the buffer would throttle a transfer to a fraction of the configured rate.</para>
///
/// <para>Asynchronous only: the throttle is a wait, and a wait on the synchronous path would block a thread.
/// Every caller of this type streams.</para></summary>
public sealed class GovernedReadStream(Stream inner, TransferGovernor governor) : Stream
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
            await governor.WaitAsync(read, cancellationToken).ConfigureAwait(false);
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A governed read waits, so it has no synchronous form.");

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
