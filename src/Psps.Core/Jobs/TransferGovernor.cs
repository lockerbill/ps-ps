using Psps.Core.Options;
using Psps.Core.Time;

namespace Psps.Core.Jobs;

/// <summary>The process-wide bandwidth throttle behind <c>jobs.maxBytesPerSecond</c> (FS §18): a token bucket
/// holding one second of budget, refilled from <paramref name="clock"/>. Background work — migration, drain,
/// rebalance, a full scrub — reads its bytes through <see cref="Psps.Core.Streams.GovernedReadStream"/> and so
/// through here, which is what keeps a rebalance from saturating the operator's uplink.
///
/// <para>A SINGLETON on purpose: the limit is for the whole process, not per job, so two migrations running at
/// once share one bucket rather than getting the configured rate each.</para>
///
/// <para>The setting is re-read on EVERY call: it is runtime-tunable, and a transfer that started under the
/// old value must pick the new one up without being restarted. Zero means unlimited, and then nothing here
/// touches the bucket at all.</para>
///
/// <para><paramref name="delay"/> is the sleep — <c>Task.Delay</c> in the server, a recorder in tests, which
/// is what makes the arithmetic assertable without anyone waiting.</para></summary>
public sealed class TransferGovernor(IPspsSettings settings, IClock clock, Func<TimeSpan, CancellationToken, Task> delay)
{
    private readonly Lock _gate = new();

    /// <summary>Bytes of budget in hand. Goes NEGATIVE when a request outruns the bucket: the caller then
    /// waits off exactly that debt, and the clock pays it back at the configured rate — which is what makes a
    /// request larger than one second's budget wait for it in full instead of never being servable.</summary>
    private double _tokens;

    private DateTimeOffset? _lastRefill;

    /// <summary>Accounts for <paramref name="bytes"/> just transferred and waits for whatever the rate says
    /// they cost. Call it AFTER the bytes moved, with the bytes that actually moved.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        if (bytes <= 0)
        {
            return ValueTask.CompletedTask;
        }

        var rate = settings.Current.Jobs.MaxBytesPerSecond;
        if (rate <= 0)
        {
            return ValueTask.CompletedTask;
        }

        TimeSpan wait;
        lock (_gate)
        {
            wait = Charge(bytes, rate);
        }

        return wait <= TimeSpan.Zero ? ValueTask.CompletedTask : new ValueTask(delay(wait, ct));
    }

    /// <summary>Refill, then spend. The bucket is capped at one second of budget, so idling does not buy a
    /// burst; the cap is re-applied on every call because the rate — and therefore the capacity — can change
    /// underneath us.</summary>
    private TimeSpan Charge(int bytes, long rate)
    {
        var now = clock.UtcNow;
        double capacity = rate;

        if (_lastRefill is { } last)
        {
            var elapsed = (now - last).TotalSeconds;
            if (elapsed > 0)
            {
                _tokens += elapsed * rate;
                _lastRefill = now;
            }
        }
        else
        {
            _tokens = capacity;
            _lastRefill = now;
        }

        _tokens = Math.Min(_tokens, capacity);
        _tokens -= bytes;

        return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / rate);
    }
}
