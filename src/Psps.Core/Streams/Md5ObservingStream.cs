using Psps.Core.Hashing;

namespace Psps.Core.Streams;

/// <summary>Read-through stream that appends everything read to an <see cref="IncrementalMd5"/> without
/// finalising it. Used by <c>UploadSessionService</c> to compute a resumable upload's PER-PART MD5 (needed
/// for the S3 composite ETag, DS §6.2) on exactly the bytes that a
/// <see cref="Psps.Core.Hashing.HashStateStream"/> wrapped around it feeds into the whole-object hash state,
/// so the two can never disagree about what was forwarded.
///
/// <para>Not thread-safe, and never seekable: seeking would desynchronise the digest from what was read.</para></summary>
internal sealed class Md5ObservingStream(Stream inner, IncrementalMd5 md5) : Stream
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

    private void Observe(ReadOnlySpan<byte> data)
    {
        if (data.Length > 0)
        {
            md5.Append(data);
        }
    }
}
