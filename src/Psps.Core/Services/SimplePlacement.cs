using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Services;

/// <summary>M1-only placement: no rules, no reservations (M2 Task 3 replaces this with
/// <c>PlacementEngine</c>, whose <c>Choose</c> returns the same shape). Returns the acceptable Active
/// partitions in preference order — most free space first — or exactly the override partition when one is
/// given. <see cref="UploadService"/> tries them in order, so a candidate that fails its prepare step falls
/// through to the next (DS §6.1 step 4).</summary>
public sealed class SimplePlacement(IPartitionRepository partitions)
{
    public async Task<IReadOnlyList<Partition>> ChooseAsync(long size, string? overrideIdOrName, CancellationToken ct)
    {
        if (overrideIdOrName is not null)
        {
            // An explicit override is a single candidate by definition: falling back to somewhere else
            // would silently ignore what the caller asked for.
            return [await ChooseOverrideAsync(size, overrideIdOrName, ct).ConfigureAwait(false)];
        }

        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        if (all.Count == 0)
        {
            throw new InsufficientStorageException("no active partitions") { Details = EmptyRejected };
        }

        var candidates = new List<(Partition Partition, long Free)>();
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

            candidates.Add((partition, free));
        }

        if (candidates.Count == 0)
        {
            throw new InsufficientStorageException("No active partition has enough free space.")
            {
                Details = new Dictionary<string, object?> { ["rejected"] = rejected },
            };
        }

        return [.. candidates.OrderByDescending(c => c.Free).Select(c => c.Partition)];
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
