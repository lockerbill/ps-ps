namespace Psps.Core.Domain;

/// <summary>The one place that decides how much space a partition is considered to have (FS §4.1, §5.4).
/// Three columns feed into it and every capacity consumer — the placement snapshot, the reservation headroom,
/// <c>GET /v1/status</c>, and the reservation SQL — must go through
/// <see cref="EffectiveCapacityBytes(Partition)"/> so they can never disagree about whether a partition has
/// room.</summary>
public static class PartitionCapacity
{
    /// <summary>The capacity to plan against: the user's override when set, otherwise what the provider
    /// reported, then clamped by any capacity shrink the upload path recorded
    /// (<see cref="Partition.CapacityShrunkBytes"/>).
    ///
    /// <para>Null means "unknown / unlimited" and only happens when nothing at all is known: a shrink alone
    /// is still a real ceiling, so it applies even to a partition whose provider reports no capacity.</para></summary>
    public static long? EffectiveCapacityBytes(this Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return EffectiveCapacityBytes(p.CapacityOverrideBytes ?? p.CapacityBytes, p.CapacityShrunkBytes);
    }

    /// <inheritdoc cref="EffectiveCapacityBytes(Partition)"/>
    public static long? EffectiveCapacityBytes(long? capacityBytes, long? capacityShrunkBytes) =>
        (capacityBytes, capacityShrunkBytes) switch
        {
            (null, null) => null,
            ({ } capacity, null) => capacity,
            (null, { } shrunk) => shrunk,
            ({ } capacity, { } shrunk) => Math.Min(capacity, shrunk),
        };
}
