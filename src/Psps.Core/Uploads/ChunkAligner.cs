namespace Psps.Core.Uploads;

/// <summary>Re-cuts one part of a resumable upload onto a provider's chunk grid (DS §6.2): Drive's 256 KiB
/// (§7.3), OneDrive's 320 KiB (§7.4), or none at all for Dropbox (§7.5, an alignment of 1 that only caps the
/// chunk size). A provider with a grid accepts a resumable chunk only when its size is a multiple of the
/// alignment — except the last one, which the session's own completion sends — and Core's part size is
/// whatever the client chose, so the two rarely line up.
///
/// <para>The logical stream is the tail carried over from the previous part followed by this part's content.
/// Of it, <see cref="Skip"/> leading bytes are dropped (bytes the provider already holds — see
/// the upload session's rewind), the next <see cref="Sendable"/> bytes go out as
/// chunks of at most <c>ChunkSize</c>, and the last <see cref="TailLength"/> bytes (always under one
/// alignment unit) are read into the new tail.</para>
///
/// <para>Nothing else is ever held: a chunk is a forward-only window onto the caller's own stream, so
/// <see cref="Buffered"/> never grows past the two tails however large the object is. That is what keeps the
/// resumable path inside the no-buffering rule (DS §6.2) — and why the sizes are computed from the DECLARED
/// content length up front rather than by reading ahead to see what is there.</para></summary>
public sealed class ChunkAligner
{
    private const int ScratchSize = 64 * 1024;

    private readonly ReadOnlyMemory<byte> _carried;
    private readonly Stream _content;
    private readonly long _alignment;
    private readonly long _chunkSize;

    private int _carriedOffset;
    private byte[] _newTail = [];
    private int _newTailLength;
    private long _skipRemaining;
    private long _sendableRemaining;
    private Slice? _openChunk;

    public ChunkAligner(ReadOnlyMemory<byte> carried, Stream content, long contentLength, long skip, long alignment, long chunkSize)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(contentLength);
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(alignment);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, alignment);

        // A chunk size off the grid would make every chunk but the first illegal at the provider, and the
        // failure would only show up as a 400 half way through a large upload.
        if (chunkSize % alignment != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "The chunk size must be a multiple of the chunk alignment.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(skip, carried.Length + contentLength, nameof(skip));
        var available = carried.Length + contentLength - skip;

        _carried = carried;
        _content = content;
        _alignment = alignment;
        _chunkSize = chunkSize;
        _skipRemaining = skip;

        Sendable = available - (available % alignment);
        TailLength = available - Sendable;
        _sendableRemaining = Sendable;
    }

    /// <summary>Bytes that go out as chunks: everything available, rounded down to the alignment.</summary>
    public long Sendable { get; }

    /// <summary>Length of the tail this part leaves behind, always under one alignment unit.</summary>
    public long TailLength { get; }

    /// <summary>What the aligner is holding in memory right now: the unconsumed part of the carried tail
    /// plus however much of the new one has been read. Never a chunk — the tests sample it while pumping.</summary>
    public long Buffered => (_carried.Length - _carriedOffset) + _newTailLength;

    /// <summary>Reads and discards the leading bytes the provider already holds. They still go past the
    /// caller's stream, because Core's hashing stream has to observe every byte of the object (DS §6.2).</summary>
    public async ValueTask SkipAsync(CancellationToken ct)
    {
        if (_skipRemaining == 0)
        {
            return;
        }

        var scratch = new byte[(int)Math.Min(ScratchSize, _skipRemaining)];
        while (_skipRemaining > 0)
        {
            var wanted = (int)Math.Min(scratch.Length, _skipRemaining);
            var read = await ReadLogicalAsync(scratch.AsMemory(0, wanted), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return; // the caller's stream ended early; the session reports it as a length mismatch.
            }

            _skipRemaining -= read;
        }
    }

    /// <summary>The next chunk to PUT, or null when <see cref="Sendable"/> is exhausted. Each chunk's body
    /// must be read to its end before the next one is asked for — it is a window onto a forward-only
    /// stream, not a buffer.</summary>
    public Chunk? NextChunk()
    {
        if (_openChunk is { Remaining: > 0, SawEof: false })
        {
            throw new InvalidOperationException("The previous chunk has not been read to its end.");
        }

        if (_sendableRemaining == 0)
        {
            return null;
        }

        var length = Math.Min(_sendableRemaining, _chunkSize);
        _sendableRemaining -= length;
        _openChunk = new Slice(this, length);
        return new Chunk(length, _openChunk);
    }

    /// <summary>Reads the remainder into the new tail and hands it over. The caller's stream is left exactly
    /// at the end of the part, so the session can still do its zero-length read on it.</summary>
    public async ValueTask<byte[]> FinishAsync(CancellationToken ct)
    {
        _newTail = new byte[TailLength];

        while (_newTailLength < _newTail.Length)
        {
            var read = await ReadLogicalAsync(_newTail.AsMemory(_newTailLength), ct).ConfigureAwait(false);
            if (read == 0)
            {
                // The caller's stream ended early. The short tail is returned as-is and never committed:
                // the session compares the bytes it read against the declared length and throws.
                return _newTail[.._newTailLength];
            }

            _newTailLength += read;
        }

        return _newTail;
    }

    /// <summary>One read of the logical stream: the carried tail first, then the caller's content.</summary>
    private async ValueTask<int> ReadLogicalAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        var fromTail = TakeCarried(buffer.Span);
        return fromTail > 0 ? fromTail : await _content.ReadAsync(buffer, ct).ConfigureAwait(false);
    }

    /// <summary>The synchronous twin, for the synchronous <see cref="Stream.Read(Span{byte})"/> a transport
    /// may still call. Never sync-over-async: it goes to the caller's own synchronous read.</summary>
    private int ReadLogical(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        var fromTail = TakeCarried(buffer);
        return fromTail > 0 ? fromTail : _content.Read(buffer);
    }

    private int TakeCarried(Span<byte> buffer)
    {
        var carriedLeft = _carried.Length - _carriedOffset;
        if (carriedLeft <= 0)
        {
            return 0;
        }

        var count = Math.Min(carriedLeft, buffer.Length);
        _carried.Span.Slice(_carriedOffset, count).CopyTo(buffer);
        _carriedOffset += count;
        return count;
    }

    /// <summary>One aligned chunk: the length to declare in <c>Content-Length</c>/<c>Content-Range</c>, and
    /// the body to send.</summary>
    public sealed record Chunk(long Length, Stream Body);

    /// <summary>The body of one chunk: a forward-only window of exactly <c>length</c> bytes onto the
    /// aligner's logical stream. Not seekable and with no <see cref="Length"/>, like every other request body
    /// the adapter builds — the size travels out of band in <c>Content-Length</c>.</summary>
    private sealed class Slice(ChunkAligner owner, long length) : Stream
    {
        private readonly long _length = length;

        public long Remaining { get; private set; } = length;

        /// <summary>The logical stream ended before the chunk was full — the caller's content was shorter
        /// than it declared. The session turns that into a length mismatch.</summary>
        public bool SawEof { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _length - Remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var wanted = Allowance(buffer.Length);
            return wanted == 0 ? 0 : Observe(owner.ReadLogical(buffer[..wanted]));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var wanted = Allowance(buffer.Length);
            return wanted == 0 ? 0 : Observe(await owner.ReadLogicalAsync(buffer[..wanted], cancellationToken).ConfigureAwait(false));
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Allowance(int requested) => (int)Math.Min(requested, Remaining);

        private int Observe(int read)
        {
            if (read <= 0)
            {
                SawEof = true;
                return 0;
            }

            Remaining -= read;
            return read;
        }
    }
}
