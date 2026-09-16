using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>jobs.maxBytesPerSecond</c> throttle (FS §18): a token bucket holding one second of budget,
/// refilled from the clock. Everything here is driven by a <see cref="FakeClock"/> and a recorded
/// <c>delay</c>, so the tests assert the wait the governor ASKS for rather than sleeping for it.</summary>
public sealed class TransferGovernorTests
{
    private readonly FakeClock _clock = new();
    private readonly FakePspsSettings _settings = new();
    private readonly List<TimeSpan> _delays = [];

    private TransferGovernor NewGovernor() =>
        new(_settings, _clock, (wait, _) =>
        {
            _delays.Add(wait);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task Zero_means_unlimited_and_never_delays()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 0;
        var governor = NewGovernor();

        for (var i = 0; i < 10; i++)
        {
            await governor.WaitAsync(1_000_000, ct);
        }

        _delays.Should().BeEmpty();
    }

    [Fact]
    public async Task A_full_bucket_is_spent_before_anything_waits()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1000;
        var governor = NewGovernor();

        await governor.WaitAsync(400, ct);
        await governor.WaitAsync(400, ct);
        _delays.Should().BeEmpty("the bucket starts with a second of budget, and 800 of 1000 bytes fit");

        await governor.WaitAsync(400, ct);

        _delays.Should().ContainSingle();
        _delays[0].TotalMilliseconds.Should().BeApproximately(200, 1, "200 of the 400 bytes were not covered, at 1000 B/s");
    }

    [Fact]
    public async Task The_bucket_refills_from_the_clock()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1000;
        var governor = NewGovernor();

        await governor.WaitAsync(400, ct);
        await governor.WaitAsync(400, ct);
        await governor.WaitAsync(400, ct);
        _delays.Should().ContainSingle();

        _clock.Advance(TimeSpan.FromSeconds(1));
        await governor.WaitAsync(400, ct);

        _delays.Should().ContainSingle("a second of budget accrued while nothing was transferring");
    }

    [Fact]
    public async Task The_bucket_never_holds_more_than_one_second_of_budget()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1000;
        var governor = NewGovernor();

        await governor.WaitAsync(1000, ct);

        // An hour of idling must not buy an hour's worth of burst: the refill tops the bucket up to one
        // second of budget and no more, so exactly one more full-rate read goes through for free.
        _clock.Advance(TimeSpan.FromHours(1));
        await governor.WaitAsync(1000, ct);
        _delays.Should().BeEmpty();

        await governor.WaitAsync(1000, ct);

        _delays.Should().ContainSingle();
        _delays[0].TotalMilliseconds.Should().BeApproximately(1000, 1);
    }

    [Fact]
    public async Task A_request_larger_than_the_bucket_waits_for_it_in_full_rather_than_forever()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1000;
        var governor = NewGovernor();

        await governor.WaitAsync(5000, ct);

        _delays.Should().ContainSingle();
        _delays[0].TotalSeconds.Should().BeApproximately(4, 0.001, "1000 bytes were already in the bucket; the other 4000 take 4 s");
    }

    [Fact]
    public async Task Turning_the_limit_off_mid_run_stops_the_delays_on_the_next_call()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1000;
        var governor = NewGovernor();

        await governor.WaitAsync(5000, ct);
        _delays.Should().ContainSingle();

        _settings.Current.Jobs.MaxBytesPerSecond = 0;
        await governor.WaitAsync(5000, ct);

        _delays.Should().ContainSingle("the setting is re-read on every call, so PATCH /v1/config takes effect at once");
    }

    [Fact]
    public async Task Nothing_read_is_nothing_to_pay_for()
    {
        var ct = TestContext.Current.CancellationToken;
        _settings.Current.Jobs.MaxBytesPerSecond = 1;
        var governor = NewGovernor();

        await governor.WaitAsync(0, ct);

        _delays.Should().BeEmpty();
    }
}
