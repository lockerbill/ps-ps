namespace Psps.Adapters.Contract;

/// <summary>A stream whose reads always fault with a distinct, recognisable exception type. Used to
/// prove an adapter propagates a content-stream fault (e.g. an upstream client disconnect) unchanged
/// rather than relabelling it as a provider/filesystem <c>StorageException</c>.</summary>
internal sealed class ThrowingStream : Stream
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

    public override int Read(byte[] buffer, int offset, int count) => throw new ThrowingStreamException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        throw new ThrowingStreamException();

    public override void Flush() => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Thrown by every read on <see cref="ThrowingStream"/>. A type no adapter would ever throw
/// itself, so its propagation unchanged through an adapter call is unambiguous proof the adapter
/// didn't swallow/relabel it.</summary>
internal sealed class ThrowingStreamException() : Exception("simulated content-stream fault.");
