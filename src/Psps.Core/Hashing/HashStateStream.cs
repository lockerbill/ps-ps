namespace Psps.Core.Hashing;

/// <summary>Read-through stream that advances <paramref name="state"/> as bytes are read from
/// <paramref name="inner"/>, without finalising it. Used to forward and hash resumable-upload parts in
/// order (DS §6.2): the caller persists <paramref name="state"/>.Export() after each part so the next
/// request (possibly after a restart) resumes hashing exactly where this one left off. Never itself
/// seekable — <see cref="Seek"/>, <see cref="SetLength"/> and setting <see cref="Position"/> always throw
/// <see cref="NotSupportedException"/>, since seeking would desynchronise the hash from what was actually
/// read — but <see cref="Length"/> and the <see cref="Position"/> getter delegate to <paramref name="inner"/>
/// when it is itself seekable (useful for progress reporting), and throw <see cref="NotSupportedException"/>
/// otherwise.</summary>
public sealed class HashStateStream(Stream inner, HashState state) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => inner.CanSeek ? inner.Length : throw new NotSupportedException();

    public override long Position
    {
        get => inner.CanSeek ? inner.Position : throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        var read = inner.Read(buffer, offset, count);
        Observe(buffer.AsSpan(offset, read));
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Observe(buffer[..read]);
        return read;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        Observe(buffer.AsSpan(offset, read));
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Observe(buffer.Span[..read]);
        return read;
    }

    public override void Flush()
    {
        // Read-only wrapper: nothing to flush.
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

    private void Observe(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return;
        }

        state.Sha256.Append(data);
        state.Md5.Append(data);
        state.Bytes += data.Length;
    }
}
