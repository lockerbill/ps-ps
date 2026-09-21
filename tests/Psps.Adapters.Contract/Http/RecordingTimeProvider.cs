namespace Psps.Adapters.Contract.Http;

/// <summary>A <see cref="TimeProvider"/> that records every wait a resilience pipeline asks for and grants
/// it instantly. It is how a backoff test asserts on the delay the pipeline CHOSE — the number Polly passed
/// to <see cref="TimeProvider.Delay(TimeSpan, CancellationToken)"/> — instead of measuring a wall clock,
/// which would make the test both slow and flaky.
///
/// <para>Polly's delays go through <see cref="TimeProvider.CreateTimer"/>, so that is the one member that
/// has to be overridden. The callback is queued rather than run inline: firing it before
/// <c>CreateTimer</c> has returned would race whatever the caller does with the timer it is still waiting
/// for.</para></summary>
internal sealed class RecordingTimeProvider : TimeProvider
{
    private readonly List<TimeSpan> _delays = [];
    private readonly Lock _gate = new();

    /// <summary>Every delay asked for, in order.</summary>
    public IReadOnlyList<TimeSpan> Delays
    {
        get
        {
            lock (_gate)
            {
                return [.. _delays];
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);

        lock (_gate)
        {
            _delays.Add(dueTime);
        }

        return new ImmediateTimer(callback, state);
    }

    private sealed class ImmediateTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private int _fired;

        public ImmediateTimer(TimerCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
            Fire();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Fire();
            }

            return true;
        }

        public void Dispose()
        {
            // Nothing to release: the callback has either run or is queued to run.
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Fire()
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ => _callback(_state));
            }
        }
    }
}
