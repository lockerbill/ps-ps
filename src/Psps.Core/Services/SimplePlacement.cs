using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Services;

/// <summary>M1-only placement: no rules, no reservations (M2 replaces this with <c>PlacementEngine</c>).
/// Picks the override partition if given, else the Active partition with the most free space.</summary>
public sealed class SimplePlacement(IPartitionRepository partitions)
{
    public async Task<Partition> ChooseAsync(long size, string? overrideIdOrName, CancellationToken ct)
    {
        if (overrideIdOrName is not null)
        {
            return await ChooseOverrideAsync(size, overrideIdOrName, ct).ConfigureAwait(false);
        }

        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        if (all.Count == 0)
        {
            throw new InsufficientStorageException("no active partitions") { Details = EmptyRejected };
        }

        Partition? best = null;
        var bestFree = long.MinValue;
        var rejected = new List<object?>();

        foreach (var partition in all)
        {
            if (partition.State != PartitionState.Active)
            {
                rejected.Add(Rejection(partition.Name, $"state {StateText(partition.State)}"));
                continue;
            }

            var free = FreeBytes(partition);
            if (free < size)
            {
                rejected.Add(Rejection(partition.Name, $"free {free} < {size}"));
                continue;
            }

            if (best is null || free > bestFree)
            {
                best = partition;
                bestFree = free;
            }
        }

        return best ?? throw new InsufficientStorageException("No active partition has enough free space.")
        {
            Details = new Dictionary<string, object?> { ["rejected"] = rejected },
        };
    }

    private async Task<Partition> ChooseOverrideAsync(long size, string overrideIdOrName, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(overrideIdOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{overrideIdOrName}' not found.");

        if (partition.State == PartitionState.ReadOnly)
        {
            throw new PartitionReadOnlyException($"Partition '{partition.Name}' is read-only.");
        }

        if (partition.State != PartitionState.Active)
        {
            throw new PartitionUnavailableException(partition.Name, $"Partition '{partition.Name}' is {StateText(partition.State)}.");
        }

        var free = FreeBytes(partition);
        if (free < size)
        {
            throw new InsufficientStorageException($"Partition '{partition.Name}' does not have enough free space.")
            {
                Details = new Dictionary<string, object?>
                {
                    ["rejected"] = new List<object?> { Rejection(partition.Name, $"free {free} < {size}") },
                },
            };
        }

        return partition;
    }

    private static Dictionary<string, object?> EmptyRejected => new() { ["rejected"] = new List<object?>() };

    private static Dictionary<string, object?> Rejection(string partition, string reason) =>
        new() { ["partition"] = partition, ["reason"] = reason };

    private static long FreeBytes(Partition partition)
    {
        var explicitCapacity = partition.CapacityOverrideBytes ?? partition.CapacityBytes;
        var headroom = explicitCapacity is null
            ? partition.HeadroomBytes
            : Math.Max(partition.HeadroomBytes, (long)(explicitCapacity.Value * partition.HeadroomPercent / 100));
        var capacity = explicitCapacity ?? long.MaxValue;

        return capacity - partition.UsedBytes - partition.ReservedBytes - headroom;
    }

    private static string StateText(PartitionState state) => state switch
    {
        PartitionState.Active => "active",
        PartitionState.ReadOnly => "readonly",
        PartitionState.Draining => "draining",
        PartitionState.Disabled => "disabled",
        PartitionState.Unreachable => "unreachable",
        _ => state.ToString(),
    };
}
