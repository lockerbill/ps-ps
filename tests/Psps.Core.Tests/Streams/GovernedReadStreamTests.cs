using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Core.Streams;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Streams;

/// <summary>The read side of the transfer throttle: a migration reads its source through this, so the bytes
/// that leave one provider are the bytes the governor is asked to pay for.</summary>
public sealed class GovernedReadStreamTests
{
    private readonly FakeClock _clock = new();
    private readonly FakePspsSettings _settings = new();
    private readonly List<TimeSpan> _delays = [];

    private TransferGovernor NewGovernor(long bytesPerSecond)
    {
        _settings.Current.Jobs.MaxBytesPerSecond = bytesPerSecond;
        return new TransferGovernor(_settings, _clock, (wait, _) =>
        {
            _delays.Add(wait);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task The_bytes_pass_through_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = TestBytes(1024);
        await using var governed = new GovernedReadStream(new MemoryStream(payload), NewGovernor(bytesPerSecond: 0));

        using var copy = new MemoryStream();
        await governed.CopyToAsync(copy, ct);

        copy.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task Every_read_is_paid_for()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var governed = new GovernedReadStream(new MemoryStream(TestBytes(300)), NewGovernor(bytesPerSecond: 100));
        var buffer = new byte[100];

        // The bucket starts with 100 bytes of budget, so the first 100-byte read is free and each one after it
        // owes a whole second more than the one before.
        (await governed.ReadAsync(buffer, ct)).Should().Be(100);
        (await governed.ReadAsync(buffer, ct)).Should().Be(100);
        (await governed.ReadAsync(buffer, ct)).Should().Be(100);

        _delays.Should().HaveCount(2);
        _delays[0].TotalSeconds.Should().BeApproximately(1, 0.001);
        _delays[1].TotalSeconds.Should().BeApproximately(2, 0.001);
    }

    [Fact]
    public async Task A_short_read_only_pays_for_the_bytes_it_actually_got()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new ShortReadStream(TestBytes(200), maxPerRead: 60);
        await using var governed = new GovernedReadStream(inner, NewGovernor(bytesPerSecond: 100));
        var buffer = new byte[100];

        (await governed.ReadAsync(buffer, ct)).Should().Be(60);
        (await governed.ReadAsync(buffer, ct)).Should().Be(60);

        // 120 bytes read against 100 of budget: 0.2 s. Charging the 100-byte BUFFER instead would have asked
        // for a full second.
        _delays.Should().ContainSingle();
        _delays[0].TotalSeconds.Should().BeApproximately(0.2, 0.001);
    }

    [Fact]
    public async Task The_end_of_the_stream_costs_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var governed = new GovernedReadStream(new MemoryStream(TestBytes(50)), NewGovernor(bytesPerSecond: 100));
        var buffer = new byte[100];

        (await governed.ReadAsync(buffer, ct)).Should().Be(50);
        (await governed.ReadAsync(buffer, ct)).Should().Be(0);

        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task Disposing_the_wrapper_disposes_the_source()
    {
        var inner = new MemoryStream(TestBytes(8));
        await new GovernedReadStream(inner, NewGovernor(bytesPerSecond: 0)).DisposeAsync();

        inner.CanRead.Should().BeFalse();
    }

    private static byte[] TestBytes(int count) => [.. Enumerable.Range(0, count).Select(i => (byte)(i % 251))];

    /// <summary>A source that never fills the buffer — what a network stream does all the time, and what
    /// makes "the bytes actually read" different from "the size of the buffer".</summary>
    private sealed class ShortReadStream(byte[] payload, int maxPerRead) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => payload.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(Math.Min(maxPerRead, buffer.Length), payload.Length - _position);
            payload.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
