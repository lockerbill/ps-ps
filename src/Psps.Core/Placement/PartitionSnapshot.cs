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

    /// <summary>Capacity = <see cref="Partition.CapacityOverrideBytes"/> ?? <see cref="Partition.CapacityBytes"/>.</summary>
    public static PartitionSnapshot From(Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);

        return new PartitionSnapshot(
            p.Id,
            p.Name,
            p.State,
            p.Tags,
            p.Priority,
            p.CapacityOverrideBytes ?? p.CapacityBytes,
            p.UsedBytes,
            p.ReservedBytes,
            p.HeadroomBytes,
            p.HeadroomPercent);
    }
}
