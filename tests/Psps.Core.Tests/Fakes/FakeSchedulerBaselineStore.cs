using System.Collections.Concurrent;
using Psps.Core.Jobs;

namespace Psps.Core.Tests.Fakes;

/// <summary>The scheduler's persisted last-tick baseline, in memory. Concurrent on purpose: the scheduler is
/// a singleton several callers tick at once, and a plain <see cref="Dictionary{TKey,TValue}"/> here would
/// turn a test of the scheduler's own locking into a test of the fake's.</summary>
internal sealed class FakeSchedulerBaselineStore : ISchedulerBaselineStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _baselines = new(StringComparer.Ordinal);

    public Task<DateTimeOffset?> GetAsync(string entry, CancellationToken ct) =>
        Task.FromResult(_baselines.TryGetValue(entry, out var at) ? at : (DateTimeOffset?)null);

    public Task SetAsync(string entry, DateTimeOffset lastTick, CancellationToken ct)
    {
        _baselines[entry] = lastTick;
        return Task.CompletedTask;
    }
}
