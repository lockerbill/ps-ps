namespace Psps.Adapters.OneDrive;

/// <summary>The stream <see cref="OneDriveAdapter.OpenReadAsync"/> hands back: a download body whose
/// disposal also disposes every <see cref="HttpResponseMessage"/> that got us to it. Without that, a caller
/// doing the obvious <c>await using var s = await OpenReadAsync(...)</c> would leak a connection per read
/// and eventually stall on the handler's connection pool.
///
/// <para>There are usually TWO responses to release, which is what makes this different from Drive's: Graph
/// answers <c>GET …/content</c> with a <c>302</c> to a pre-authenticated URL, and the redirect is followed
/// by hand (the download host refuses an <c>Authorization</c> header). Both the redirect's response and the
/// download's hold a connection until they are disposed.</para></summary>
internal sealed class OneDriveResponseStream(Stream body, IReadOnlyList<HttpResponseMessage> responses) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>Not supported, like <see cref="Position"/> and <see cref="Seek"/>: <see cref="CanSeek"/> is
    /// false, and <see cref="Stream"/>'s contract says a non-seekable stream throws here. Graph does report
    /// a <c>Content-Length</c>, but answering with it would let a caller believe the stream is measurable
    /// and then reposition-able; Core learns an object's length from <c>StatAsync</c>, and a ranged read's
    /// length is the range the caller asked for.</summary>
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
            DisposeResponses();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await body.DisposeAsync().ConfigureAwait(false);
        DisposeResponses();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void DisposeResponses()
    {
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }
}
