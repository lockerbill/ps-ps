using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using DropboxGate = Psps.Adapters.Dropbox.TimedGate;
using DropboxResponseWait = Psps.Adapters.Dropbox.ResponseWaitContent;
using OneDriveGate = Psps.Adapters.OneDrive.TimedGate;
using OneDriveResponseWait = Psps.Adapters.OneDrive.ResponseWaitContent;

namespace Psps.Adapters.Contract.Http;

/// <summary>The timing gate both HTTP adapters keep their own copy of (DS §7.4, §7.5), pinned directly
/// rather than through an adapter call: a timer that outlives its gate cancels a disposed source on a
/// thread nobody is watching, and a response-wait timer armed by a body that never finished sending would
/// turn a caller's own fault into a provider timeout. One derived class per copy, so the two copies cannot
/// drift without a fact failing.
///
/// <para>All on a <see cref="FakeTimeProvider"/>: nothing here waits on the wall clock.</para></summary>
public abstract class TimedGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private protected abstract IGateUnderTest Create(TimeProvider time, TimeSpan timeout, CancellationToken ct);

    private protected abstract HttpContent ResponseWait(HttpContent inner, Action onSent);

    /// <summary>A disposed gate's source is gone: a timer created now would cancel it later and throw on
    /// whatever thread the timer fires on. Arming it is a silent no-op.</summary>
    [Fact]
    public void Arm_after_Dispose_creates_no_timer_and_does_not_throw()
    {
        var time = new CountingTimeProvider();
        var gate = Create(time, Timeout, CancellationToken.None);
        gate.Dispose();

        var arm = () => gate.Arm();
        arm.Should().NotThrow();

        time.TimersCreated.Should().Be(0);
        var advance = () => time.Advance(Timeout * 2);
        advance.Should().NotThrow("no timer survived to cancel a disposed source");
    }

    /// <summary>The race the lock exists for: a body finishing on the transport's thread (arming) while
    /// the send that owns the gate unwinds on another (disposing). Whatever the interleaving, nothing
    /// throws, then or when the clock later passes the timeout.</summary>
    [Fact]
    public void Concurrent_Arm_and_Dispose_never_throw()
    {
        var time = new CountingTimeProvider();

        var race = () =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                var gate = Create(time, Timeout, CancellationToken.None);
                Parallel.Invoke(gate.Arm, gate.Dispose);
                time.Advance(Timeout * 2);
            }
        };

        race.Should().NotThrow();
    }

    /// <summary>A second <see cref="IGateUnderTest.Arm"/> neither adds a timer nor restarts the one already
    /// counting: the deadline is the FIRST arm's.</summary>
    [Fact]
    public void Arm_twice_starts_one_timer()
    {
        var time = new CountingTimeProvider();
        using var gate = Create(time, Timeout, CancellationToken.None);

        gate.Arm();
        time.Advance(Timeout / 2);
        gate.Arm();

        time.TimersCreated.Should().Be(1);
        gate.Token.IsCancellationRequested.Should().BeFalse();

        time.Advance(Timeout / 2);
        gate.Token.IsCancellationRequested.Should().BeTrue("the deadline was set by the first arm, not moved by the second");
    }

    /// <summary>A body that faults half-way never reached the provider whole, so there is no answer to wait
    /// for: the response-wait timer must not start, and the send surfaces the body's own fault rather than a
    /// timeout. Arming in a <c>finally</c> would start it anyway.</summary>
    [Fact]
    public async Task A_failed_serialisation_never_arms_the_response_wait_timer()
    {
        var time = new CountingTimeProvider();
        using var gate = Create(time, Timeout, CancellationToken.None);

        var handler = new ScriptedHandler();
        handler.Always(_ => true, _ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Put, "https://upload.example.test/x")
        {
            Content = ResponseWait(new StreamContent(new BreaksMidCopyStream()), gate.Arm),
        };

        var send = async () => await client.SendAsync(request, gate.Token);
        await send.Should().ThrowAsync<ThrowingStreamException>();

        time.Advance(Timeout * 2);

        gate.Token.IsCancellationRequested.Should().BeFalse("a body that never finished sending armed nothing");
        time.TimersCreated.Should().Be(0);
    }

    /// <summary>The other half of the same rule: a body written in full arms the timer, counting from the
    /// moment the write finished.</summary>
    [Fact]
    public async Task A_fully_sent_body_arms_the_response_wait_timer()
    {
        var time = new CountingTimeProvider();
        using var gate = Create(time, Timeout, CancellationToken.None);
        using var content = ResponseWait(new ByteArrayContent([1, 2, 3]), gate.Arm);
        using var wire = new MemoryStream();

        await content.CopyToAsync(wire, TestContext.Current.CancellationToken);

        wire.ToArray().Should().Equal(1, 2, 3);
        time.TimersCreated.Should().Be(1);
        time.Advance(Timeout);
        gate.Token.IsCancellationRequested.Should().BeTrue();
    }

    /// <summary>What each adapter's copy is driven through: the members the facts above need, nothing
    /// else.</summary>
    private protected interface IGateUnderTest : IDisposable
    {
        CancellationToken Token { get; }

        void Arm();
    }

    /// <summary>A <see cref="FakeTimeProvider"/> that counts the timers asked of it.</summary>
    private sealed class CountingTimeProvider : FakeTimeProvider
    {
        private int _created;

        public int TimersCreated => Volatile.Read(ref _created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _created);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>Hands out one read's worth of bytes, then faults: a caller's body that breaks mid-copy.</summary>
    private sealed class BreaksMidCopyStream : Stream
    {
        private bool _served;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_served)
            {
                throw new ThrowingStreamException();
            }

            _served = true;
            buffer[..Math.Min(4, buffer.Length)].Fill(7);
            return Math.Min(4, buffer.Length);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary><see cref="TimedGateTests"/> against OneDrive's copy.</summary>
public sealed class OneDriveTimedGateTests : TimedGateTests
{
    private protected override IGateUnderTest Create(TimeProvider time, TimeSpan timeout, CancellationToken ct) =>
        new Gate(new OneDriveGate(time, timeout, ct));

    private protected override HttpContent ResponseWait(HttpContent inner, Action onSent) => new OneDriveResponseWait(inner, onSent);

    private sealed class Gate(OneDriveGate inner) : IGateUnderTest
    {
        public CancellationToken Token => inner.Token;

        public void Arm() => inner.Arm();

        public void Dispose() => inner.Dispose();
    }
}

/// <summary><see cref="TimedGateTests"/> against Dropbox's copy.</summary>
public sealed class DropboxTimedGateTests : TimedGateTests
{
    private protected override IGateUnderTest Create(TimeProvider time, TimeSpan timeout, CancellationToken ct) =>
        new Gate(new DropboxGate(time, timeout, ct));

    private protected override HttpContent ResponseWait(HttpContent inner, Action onSent) => new DropboxResponseWait(inner, onSent);

    private sealed class Gate(DropboxGate inner) : IGateUnderTest
    {
        public CancellationToken Token => inner.Token;

        public void Arm() => inner.Arm();

        public void Dispose() => inner.Dispose();
    }
}
