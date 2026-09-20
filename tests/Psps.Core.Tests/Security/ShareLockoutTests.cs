using FluentAssertions;
using Psps.Core.Security;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Security;

/// <summary>DS §9.4: "failed password attempts counted per token, lock 15 min after 10". The clock is a
/// <see cref="FakeClock"/>, so the lock's expiry is asserted rather than waited for.</summary>
public sealed class ShareLockoutTests
{
    [Fact]
    public void Nine_failures_do_not_lock_and_the_tenth_does()
    {
        var clock = new FakeClock();
        var lockout = new ShareLockout(clock);

        for (var i = 0; i < 9; i++)
        {
            lockout.RecordFailure("sh_1");
            lockout.IsLocked("sh_1", out _).Should().BeFalse($"failure {i + 1} of {ShareLockout.MaxFailures}");
        }

        lockout.RecordFailure("sh_1");

        lockout.IsLocked("sh_1", out var remaining).Should().BeTrue();
        remaining.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void The_lock_elapses_after_the_duration_and_the_counter_starts_again()
    {
        var clock = new FakeClock();
        var lockout = new ShareLockout(clock);
        for (var i = 0; i < ShareLockout.MaxFailures; i++)
        {
            lockout.RecordFailure("sh_1");
        }

        clock.Advance(ShareLockout.Duration);

        lockout.IsLocked("sh_1", out _).Should().BeFalse();

        // The counter restarted with the lock: it takes ten more failures, not one, to lock again.
        for (var i = 0; i < 9; i++)
        {
            lockout.RecordFailure("sh_1");
            lockout.IsLocked("sh_1", out _).Should().BeFalse($"failure {i + 1} of the second run");
        }

        lockout.RecordFailure("sh_1");
        lockout.IsLocked("sh_1", out _).Should().BeTrue();
    }

    [Fact]
    public void Reset_clears_the_failures_counted_so_far()
    {
        var clock = new FakeClock();
        var lockout = new ShareLockout(clock);
        for (var i = 0; i < 5; i++)
        {
            lockout.RecordFailure("sh_1");
        }

        lockout.Reset("sh_1");

        for (var i = 0; i < 5; i++)
        {
            lockout.RecordFailure("sh_1");
            lockout.IsLocked("sh_1", out _).Should().BeFalse($"failure {i + 1} after the reset");
        }
    }

    [Fact]
    public void Two_shares_are_counted_independently()
    {
        var clock = new FakeClock();
        var lockout = new ShareLockout(clock);

        for (var i = 0; i < ShareLockout.MaxFailures; i++)
        {
            lockout.RecordFailure("sh_1");
        }

        lockout.IsLocked("sh_1", out _).Should().BeTrue();
        lockout.IsLocked("sh_2", out _).Should().BeFalse();
    }

    [Fact]
    public void An_unknown_share_is_never_locked()
    {
        var lockout = new ShareLockout(new FakeClock());

        lockout.IsLocked("sh_never_seen", out var remaining).Should().BeFalse();
        remaining.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Concurrent_failures_on_one_share_are_all_counted()
    {
        var clock = new FakeClock();
        var lockout = new ShareLockout(clock);

        // The lockout is a process-wide singleton behind an anonymous endpoint: the ten attempts that trip it
        // can arrive on ten threads at once, and a lost increment is a permit an attacker gets for free.
        Parallel.For(0, ShareLockout.MaxFailures, _ => lockout.RecordFailure("sh_1"));

        lockout.IsLocked("sh_1", out var remaining).Should().BeTrue();
        remaining.Should().Be(TimeSpan.FromMinutes(15));
    }
}
