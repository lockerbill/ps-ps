using System.Runtime.ExceptionServices;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;

namespace Psps.Adapters.S3;

/// <summary>The request body the SDK reads for a <c>PutObject</c>/<c>UploadPart</c>: a forward-only view
/// over the caller's content stream that stops after <paramref name="declaredLength"/> bytes and feeds
/// everything it hands out into up to two running MD5s — the per-part digest (checked against the part's
/// ETag) and the whole-object digest that survives a resume in the session state.
///
/// <para>Deliberately not seekable and deliberately without a <see cref="Length"/>: the caller's stream is
/// an HTTP request body (Core's hashing/length-enforcing streams behave the same way), so nothing here may
/// buffer it or rewind it. The SDK is told the size out of band (<c>Headers.ContentLength</c> /
/// <c>PartSize</c>) and its own retries are disabled, since a replay would send a truncated body.</para>
///
/// <para>Disposing this stream does NOT dispose the caller's stream — the SDK disposes the request body in
/// its cleanup, and the caller (Core) owns the content stream well beyond one request.</para></summary>
internal sealed class S3BodyStream(Stream inner, long declaredLength, IncrementalMd5? partMd5 = null, IncrementalMd5? objectMd5 = null, bool declareSeekable = false) : Stream
{
    private long _bytesRead;
    private bool _sawEarlyEof;

    /// <summary>Bytes handed to the SDK so far, i.e. bytes actually taken from the caller's stream.</summary>
    public long BytesRead => _bytesRead;

    /// <summary>The caller's stream ended before <c>declaredLength</c> bytes had been read. The request is
    /// short, and the adapter reports it as a length mismatch rather than whatever protocol-level failure
    /// the truncated body provoked.</summary>
    public bool SawEarlyEof => _sawEarlyEof;

    /// <summary>The first exception the caller's stream threw, if any (e.g. a client disconnect). The
    /// adapter rethrows it unchanged instead of the SDK's wrapper, because a content-stream fault is the
    /// caller's error, not a provider error (<see cref="IStorageAdapter.PutAsync"/>).</summary>
    public Exception? CallerFault { get; private set; }

    public override bool CanRead => true;

    /// <summary>Normally false. <c>UploadPart</c> is the exception: the SDK wraps that request's body in a
    /// <c>PartialWrapperStream</c>, which insists on a seekable base stream with a known length (see
    /// <see cref="Seek"/>). Saying yes costs nothing here — the length is known up front and the position is
    /// counted — and every backwards move is still refused, so the caller's stream is never rewound and
    /// nothing is ever buffered.</summary>
    public override bool CanSeek => declareSeekable;

    public override bool CanWrite => false;

    public override long Length => declareSeekable ? declaredLength : throw new NotSupportedException();

    public override long Position
    {
        get => _bytesRead;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        var toRead = Allowance(buffer.Length);
        if (toRead == 0)
        {
            return 0;
        }

        int read;
        try
        {
            read = inner.Read(buffer[..toRead]);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        return Observe(buffer, read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var toRead = Allowance(buffer.Length);
        if (toRead == 0)
        {
            return 0;
        }

        int read;
        try
        {
            read = await inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        return Observe(buffer.Span, read);
    }

    /// <summary>The zero-length read every body-carrying call must end with (see
    /// <see cref="IStorageAdapter.PutAsync"/>): Core's hashing stream finalises the blob hash on it, and its
    /// length-enforcing stream can only tell a too-long body from a correct one once it happens. A byte that
    /// does come back means the caller holds more than it declared.</summary>
    public async ValueTask DrainAsync(string what, CancellationToken ct)
    {
        var probe = new byte[1];

        int read;
        try
        {
            read = await inner.ReadAsync(probe, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CallerFault ??= ex;
            throw;
        }

        if (read > 0)
        {
            throw new StorageException("s3", $"{what} is longer than the declared length.");
        }
    }

    /// <summary>Turns whatever went wrong during a body-carrying request into the exception the caller
    /// expects: the caller's own fault unchanged (a client disconnect is not a provider error), a length
    /// mismatch when the content stream ended early, or the provider failure the SDK reported.</summary>
    public Exception Translate(Exception ex, string what)
    {
        if (CallerFault is { } fault)
        {
            ExceptionDispatchInfo.Capture(fault).Throw();
        }

        if (_sawEarlyEof)
        {
            return new StorageException("s3", $"{what} length mismatch: the content stream ended after {_bytesRead} bytes.", inner: ex);
        }

        return ex;
    }

    public override void Flush() => throw new NotSupportedException();

    /// <summary>Only ever a no-op seek to where the stream already stands (the SDK re-asserts the body's
    /// original position before sending). Anything else would need the caller's forward-only content stream
    /// rewound, which is impossible without buffering it.</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _bytesRead + offset,
            SeekOrigin.End => declaredLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (!declareSeekable || target != _bytesRead)
        {
            throw new NotSupportedException("The upload body cannot be repositioned: it is the caller's forward-only content stream.");
        }

        return _bytesRead;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Allowance(int requested)
    {
        var remaining = declaredLength - _bytesRead;
        return remaining <= 0 ? 0 : (int)Math.Min(requested, remaining);
    }

    private int Observe(ReadOnlySpan<byte> buffer, int read)
    {
        if (read <= 0)
        {
            _sawEarlyEof = true;
            return 0;
        }

        partMd5?.Append(buffer[..read]);
        objectMd5?.Append(buffer[..read]);
        _bytesRead += read;
        return read;
    }
}
