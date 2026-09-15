using FluentAssertions;
using Psps.Adapters.GoogleDrive;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The tail-buffer pump behind Drive's resumable upload (DS §6.2, §7.3). Drive accepts a resumable
/// chunk only when its size is a multiple of 256 KiB — except the very last one — so every part the session
/// is handed has to be re-cut on that grid: what fits goes out, and the remainder is carried in memory (well
/// under 256 KiB) and prepended to the next part.
///
/// <para>The one thing these tests exist to pin is that re-cutting never turns into buffering: the aligner
/// holds the two tails and nothing else, whatever the size of the object going past it.</para></summary>
public sealed class ChunkAlignerTests
{
    private const int Alignment = 256 * 1024;

    private const int ChunkSize = 8 * 1024 * 1024;

    /// <summary>The brief's case: a carried tail plus a part, re-cut on the 256 KiB grid.</summary>
    [Fact]
    public async Task Emits_aligned_chunks_and_carries_the_remainder_as_the_new_tail()
    {
        var carried = Bytes(300_000, seed: 1);
        var input = Bytes(1_000_000, seed: 2);

        var run = await PumpAsync(carried, input);

        run.Chunks.Should().NotBeEmpty();
        run.Chunks.Should().OnlyContain(chunk => chunk.Length % Alignment == 0, "Drive refuses a non-final chunk that is not a multiple of 256 KiB");
        run.Chunks.Should().OnlyContain(chunk => chunk.Length <= ChunkSize);
        run.Tail.Length.Should().BeLessThan(Alignment).And.Be((carried.Length + input.Length) % Alignment);
        run.Forwarded.Concat(run.Tail).Should().Equal(carried.Concat(input), "the pump re-cuts the stream and changes nothing else");
    }

    /// <summary>The no-buffering rule, measured: the aligner is sampled on every read the caller's stream
    /// serves, and what it holds never grows past the two tails — never a chunk, let alone the object.</summary>
    [Fact]
    public async Task Never_holds_more_than_one_chunk_in_flight()
    {
        var carried = Bytes(200_000, seed: 3);
        var input = Bytes((20 * 1024 * 1024) + 12_345, seed: 4);

        var run = await PumpAsync(carried, input);

        run.Chunks.Select(chunk => chunk.Length).Should().Equal(ChunkSize, ChunkSize, 4 * 1024 * 1024);
        run.PeakBuffered.Should().BeLessThanOrEqualTo(ChunkSize + Alignment);
        run.PeakBuffered.Should().BeLessThanOrEqualTo(2 * Alignment, "only the carried tail and the one being built are ever in memory");
        run.Forwarded.Concat(run.Tail).Should().Equal(carried.Concat(input));
    }

    [Fact]
    public async Task An_input_shorter_than_the_alignment_emits_nothing_and_grows_the_tail()
    {
        var carried = Bytes(100, seed: 5);
        var input = Bytes(1_000, seed: 6);

        var run = await PumpAsync(carried, input);

        run.Chunks.Should().BeEmpty("nothing on the 256 KiB grid has accumulated yet");
        run.Tail.Should().Equal(carried.Concat(input));
    }

    /// <summary>A part whose leading bytes Drive already holds (the ADR-0017 crash window, reconciled by
    /// <c>RewindAsync</c>): they are read from the caller — Core's hashing stream has to see every byte —
    /// and then dropped instead of being sent a second time.</summary>
    [Fact]
    public async Task Skipped_bytes_are_read_from_the_caller_but_never_forwarded()
    {
        var input = Bytes(1_000_000, seed: 7);

        var run = await PumpAsync([], input, skip: Alignment);

        run.ContentRead.Should().Be(input.Length, "every byte still goes past Core's hashing stream");
        run.Forwarded.Concat(run.Tail).Should().Equal(input.Skip(Alignment));
    }

    /// <summary>A skip wider than the carried tail eats the tail first: the tail's bytes sit in front of the
    /// part's in the object, so they are the first ones the provider already has.</summary>
    [Fact]
    public async Task A_skip_consumes_the_carried_tail_before_the_content()
    {
        var carried = Bytes(1_000, seed: 8);
        var input = Bytes(1_000_000, seed: 9);

        var run = await PumpAsync(carried, input, skip: Alignment);

        run.Forwarded.Concat(run.Tail).Should().Equal(carried.Concat(input).Skip(Alignment));
    }

    [Fact]
    public void A_chunk_size_that_is_not_a_multiple_of_the_alignment_is_refused()
    {
        var build = () => new ChunkAligner(ReadOnlyMemory<byte>.Empty, new MemoryStream(), 0, 0, Alignment, ChunkSize + 1);

        build.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static byte[] Bytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Drives one part through the aligner exactly as the session does — skip, then chunk after
    /// chunk, then the new tail — recording what went out and the most the aligner ever held.</summary>
    private static async Task<PumpRun> PumpAsync(byte[] carried, byte[] input, long skip = 0)
    {
        var ct = TestContext.Current.CancellationToken;

        ChunkAligner? aligner = null;
        long peak = 0;
        var content = new ProbingStream(input, () => peak = Math.Max(peak, aligner?.Buffered ?? 0));

        aligner = new ChunkAligner(carried, content, input.Length, skip, Alignment, ChunkSize);
        await aligner.SkipAsync(ct);

        var chunks = new List<byte[]>();
        while (aligner.NextChunk() is { } chunk)
        {
            var body = new MemoryStream();

            // Small reads on purpose: a chunk that was buffered whole would show up as a jump in Buffered
            // long before the last of them.
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await chunk.Body.ReadAsync(buffer, ct)) > 0)
            {
                body.Write(buffer, 0, read);
                peak = Math.Max(peak, aligner.Buffered);
            }

            body.Length.Should().Be(chunk.Length, "a chunk body delivers exactly the length it declared");
            chunks.Add(body.ToArray());
        }

        var tail = await aligner.FinishAsync(ct);
        peak = Math.Max(peak, aligner.Buffered);

        return new PumpRun(chunks, tail, peak, content.BytesRead);
    }

    private sealed record PumpRun(IReadOnlyList<byte[]> Chunks, byte[] Tail, long PeakBuffered, long ContentRead)
    {
        public IEnumerable<byte> Forwarded => Chunks.SelectMany(chunk => chunk);
    }

    /// <summary>The caller's content stream, which calls back on every read so the aligner can be sampled
    /// from inside its own pumping rather than only between chunks.</summary>
    private sealed class ProbingStream(byte[] data, Action onRead) : Stream
    {
        private int _position;

        public long BytesRead => _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            onRead();

            var count = Math.Min(data.Length - _position, buffer.Length);
            if (count <= 0)
            {
                return 0;
            }

            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Task.FromResult(Read(buffer.AsSpan(offset, count)));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
