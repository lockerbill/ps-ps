using System.Collections.Concurrent;

namespace Psps.Core.Services;

/// <summary>Consecutive health-check failure counters, one per partition (contracts.md "Health checks",
/// FS §4.3): three in a row trips the breaker. Registered as a SINGLETON deliberately, because
/// <see cref="HealthService"/> itself is scoped (it depends on scoped repositories) — this is where the
/// breaker's memory actually lives across scopes and across the periodic sweep's iterations. Lost on
/// process restart, same as any other in-memory breaker state; a restart's first sweep starts every
/// partition's counter at zero.</summary>
public sealed class HealthState
{
    private readonly ConcurrentDictionary<string, int> _consecutiveFailures = new(StringComparer.Ordinal);

    /// <summary>Increments and returns the partition's consecutive-failure count.</summary>
    public int RecordFailure(string partitionId) =>
        _consecutiveFailures.AddOrUpdate(partitionId, 1, (_, count) => count + 1);

    /// <summary>Clears the partition's consecutive-failure count: after a successful check, but also
    /// whenever something else has taken the partition's state out of the breaker's hands — a manual
    /// <c>PATCH</c> (<see cref="PartitionService.UpdateAsync"/>) or removing the partition outright
    /// (<see cref="PartitionService.RemoveAsync"/>). A stale count left over from before either of those
    /// must not silently trip the breaker on the partition's very next (first, post-change) failure.</summary>
    public void Reset(string partitionId) => _consecutiveFailures.TryRemove(partitionId, out _);
}
