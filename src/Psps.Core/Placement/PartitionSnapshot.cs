using Psps.Core.Domain;

namespace Psps.Core.Placement;

/// <summary>Immutable copy of a <see cref="Partition"/> for the pure <see cref="PlacementEngine"/> (DS §8.1).</summary>
public sealed record PartitionSnapshot(
    string Id,
    string Name,
    PartitionState State,
    IReadOnlyList<string> Tags,
    int Priority,
    long? CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long HeadroomBytes,
    double HeadroomPercent)
{
    /// <summary>capacity − used − reserved − headroom (headroom = max(HeadroomBytes, capacity·HeadroomPercent/100));
    /// may be negative; null when <see cref="CapacityBytes"/> is null (unlimited).</summary>
    public long? FreeBytes
    {
        get
        {
            if (CapacityBytes is not { } capacity)
            {
                return null;
            }

            var headroom = Math.Max(HeadroomBytes, (long)(capacity * HeadroomPercent / 100));
            return capacity - UsedBytes - ReservedBytes - headroom;
        }
    }

    /// <summary>Capacity comes from <see cref="PartitionCapacity.EffectiveCapacityBytes(Partition)"/> — the
    /// user's override or the provider's figure, clamped by any recorded capacity shrink — so the engine
    /// never offers space a failed upload has already proved is not there.</summary>
    public static PartitionSnapshot From(Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);

        return new PartitionSnapshot(
            p.Id,
            p.Name,
            p.State,
            p.Tags,
            p.Priority,
            p.EffectiveCapacityBytes(),
            p.UsedBytes,
            p.ReservedBytes,
            p.HeadroomBytes,
            p.HeadroomPercent);
    }
}
