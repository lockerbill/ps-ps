using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

public sealed class HashStateStreamTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(1000)]
    public void Reading_through_odd_chunk_sizes_produces_the_same_digests_as_one_shot(int chunkSize)
    {
        var data = new byte[50_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = SHA256.HashData(data);
        var expectedMd5 = MD5.HashData(data);

        var state = HashState.New();
        using var source = new MemoryStream(data);
        using var wrapped = new HashStateStream(source, state);

        var buffer = new byte[chunkSize];
        long total = 0;
        int read;
        while ((read = wrapped.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        total.Should().Be(data.Length);
        state.Bytes.Should().Be(data.Length);
        state.Sha256.Finish().Should().Equal(expectedSha256);
        state.Md5.Finish().Should().Equal(expectedMd5);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(1000)]
    public async Task Reading_through_odd_chunk_sizes_via_ReadAsync_produces_the_same_digests_as_one_shot(int chunkSize)
    {
        var data = new byte[50_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = SHA256.HashData(data);
        var expectedMd5 = MD5.HashData(data);

        var state = HashState.New();
        await using var source = new MemoryStream(data);
        await using var wrapped = new HashStateStream(source, state);

        var buffer = new byte[chunkSize];
        long total = 0;
        int read;
        while ((read = await wrapped.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken)) > 0)
        {
            total += read;
        }

        total.Should().Be(data.Length);
        state.Bytes.Should().Be(data.Length);
        state.Sha256.Finish().Should().Equal(expectedSha256);
        state.Md5.Finish().Should().Equal(expectedMd5);
    }

    [Fact]
    public void Reading_via_Span_overload_advances_the_state()
    {
        var data = new byte[10_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = SHA256.HashData(data);

        var state = HashState.New();
        using var source = new MemoryStream(data);
        using var wrapped = new HashStateStream(source, state);

        Span<byte> buffer = new byte[333];
        int read;
        while ((read = wrapped.Read(buffer)) > 0)
        {
        }

        state.Bytes.Should().Be(data.Length);
        state.Sha256.Finish().Should().Equal(expectedSha256);
    }

    [Fact]
    public async Task Reading_via_Memory_overload_advances_the_state()
    {
        var data = new byte[10_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = SHA256.HashData(data);

        var state = HashState.New();
        await using var source = new MemoryStream(data);
        await using var wrapped = new HashStateStream(source, state);

        Memory<byte> buffer = new byte[333];
        int read;
        while ((read = await wrapped.ReadAsync(buffer, TestContext.Current.CancellationToken)) > 0)
        {
        }

        state.Bytes.Should().Be(data.Length);
        state.Sha256.Finish().Should().Equal(expectedSha256);
    }

    [Fact]
    public void Partial_reads_are_honoured_and_only_the_read_bytes_are_hashed()
    {
        var data = new byte[100];
        Random.Shared.NextBytes(data);

        using var source = new PartialReadStream(data, maxPerRead: 17);
        var state = HashState.New();
        using var wrapped = new HashStateStream(source, state);

        var buffer = new byte[100];
        var offset = 0;
        int read;
        while ((read = wrapped.Read(buffer, offset, buffer.Length - offset)) > 0)
        {
            offset += read;
        }

        offset.Should().Be(data.Length);
        state.Bytes.Should().Be(data.Length);
        state.Sha256.Finish().Should().Equal(SHA256.HashData(data));
    }

    [Fact]
    public void State_advances_across_multiple_reads_without_finalising()
    {
        var data = new byte[10];
        Random.Shared.NextBytes(data);

        var state = HashState.New();
        using var source = new MemoryStream(data);
        using var wrapped = new HashStateStream(source, state);

        var buffer = new byte[5];
        wrapped.Read(buffer, 0, 5).Should().Be(5);

        state.Bytes.Should().Be(5);

        // The stream never finalises: appending more bytes to the underlying hashes must still work.
        var act = () => state.Sha256.Append([]);
        act.Should().NotThrow();
    }

    [Fact]
    public void Only_read_supports_seek_and_write_are_not_supported()
    {
        using var source = new MemoryStream(new byte[10]);
        var state = HashState.New();
        using var wrapped = new HashStateStream(source, state);

        wrapped.CanRead.Should().BeTrue();
        wrapped.CanSeek.Should().BeFalse();
        wrapped.CanWrite.Should().BeFalse();

        var seek = () => wrapped.Seek(0, SeekOrigin.Begin);
        var setLength = () => wrapped.SetLength(1);
        var write = () => wrapped.Write(new byte[1], 0, 1);
        var setPosition = () => wrapped.Position = 0;

        seek.Should().Throw<NotSupportedException>();
        setLength.Should().Throw<NotSupportedException>();
        write.Should().Throw<NotSupportedException>();
        setPosition.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Length_and_Position_delegate_to_a_seekable_inner_stream()
    {
        using var source = new MemoryStream(new byte[10]);
        var state = HashState.New();
        using var wrapped = new HashStateStream(source, state);

        wrapped.Length.Should().Be(10);
        wrapped.Read(new byte[4], 0, 4).Should().Be(4);
        wrapped.Position.Should().Be(4);
    }

    [Fact]
    public void Length_and_Position_throw_when_inner_stream_cannot_seek()
    {
        using var source = new PartialReadStream(new byte[10], maxPerRead: 4);
        var state = HashState.New();
        using var wrapped = new HashStateStream(source, state);

        var length = () => wrapped.Length;
        var position = () => wrapped.Position;

        length.Should().Throw<NotSupportedException>();
        position.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Dispose_disposes_the_inner_stream()
    {
        var recording = new RecordingDisposeStream();
        var state = HashState.New();
        var wrapped = new HashStateStream(recording, state);

        wrapped.Dispose();

        recording.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DisposeAsync_disposes_the_inner_stream()
    {
        var recording = new RecordingDisposeStream();
        var state = HashState.New();
        var wrapped = new HashStateStream(recording, state);

        await wrapped.DisposeAsync();

        recording.DisposedAsyncCalled.Should().BeTrue();
    }

    [Fact]
    public void Reading_after_dispose_throws_ObjectDisposedException()
    {
        var source = new MemoryStream(new byte[10]);
        var state = HashState.New();
        var wrapped = new HashStateStream(source, state);
        wrapped.Dispose();

        var act = () => wrapped.Read(new byte[1], 0, 1);

        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task Reading_after_DisposeAsync_throws_ObjectDisposedException()
    {
        var source = new MemoryStream(new byte[10]);
        var state = HashState.New();
        var wrapped = new HashStateStream(source, state);
        await wrapped.DisposeAsync();

        var act = () => wrapped.Read(new byte[1], 0, 1);

        act.Should().Throw<ObjectDisposedException>();
    }

    /// <summary>Records whether it was disposed synchronously and/or asynchronously, while remaining a
    /// working stream in between (backed by a real <see cref="MemoryStream"/>), to verify that
    /// <see cref="HashStateStream.Dispose()"/>/<see cref="HashStateStream.DisposeAsync()"/> propagate to
    /// the inner stream.</summary>
    private sealed class RecordingDisposeStream : Stream
    {
        private readonly MemoryStream _inner = new(new byte[10]);

        public bool Disposed { get; private set; }

        public bool DisposedAsyncCalled { get; private set; }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override void Flush() => _inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            DisposedAsyncCalled = true;
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A stream that never returns more than <paramref name="maxPerRead"/> bytes per call, to
    /// exercise partial-read handling.</summary>
    private sealed class PartialReadStream(byte[] data, int maxPerRead) : Stream
    {
        private int _position;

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
            var remaining = data.Length - _position;
            var toRead = Math.Min(Math.Min(count, maxPerRead), remaining);
            if (toRead <= 0)
            {
                return 0;
            }

            Array.Copy(data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
