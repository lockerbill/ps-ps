using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Runs one partition's health check now (<c>POST /v1/partitions/{id}/health</c>, FS §4.3).</summary>
public interface IHealthProbe
{
    /// <summary>Checks the partition and returns it as stored after the check.</summary>
    Task<Partition> CheckAsync(string idOrName, CancellationToken ct);
}

/// <summary>The M2.5 on-demand half of FS §4.3: call the provider, record the outcome and refresh what it
/// reports about the account. The scheduled loop, the consecutive-failure breaker that moves a partition to
/// <see cref="PartitionState.Unreachable"/>, and the <see cref="Partition.PreviousState"/> restore on recovery
/// arrive with the hosted health service in M2.6 — this class stays the single place that performs one check,
/// so that service can call it rather than duplicating the provider call.</summary>
public sealed class HealthProbe(IPartitionRepository partitions, IAdapterRegistry adapters, IClock clock) : IHealthProbe
{
    public async Task<Partition> CheckAsync(string idOrName, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        var result = await ProbeAsync(partition, ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        await partitions
            .RecordHealthAsync(partition.Id, result.Ok, result.Error, now, shrinkCapacityToUsed: false, ct)
            .ConfigureAwait(false);

        // Only a successful check has anything trustworthy to say about capacity; a failed one leaves the
        // last known figures (including a capacity the upload path shrank) exactly as they were.
        if (result.Ok && result.Quota is { } quota)
        {
            await partitions
                .RecordQuotaAsync(partition.Id, quota.CapacityBytes, quota.UsedBytes, ct)
                .ConfigureAwait(false);
        }

        return await partitions.GetByIdAsync(partition.Id, ct).ConfigureAwait(false) ?? partition;
    }

    /// <summary>A provider failure is the health check's *answer*, not an error to propagate: the endpoint
    /// must still return the partition (now marked unhealthy) so the caller can see why.</summary>
    private async Task<HealthResult> ProbeAsync(Partition partition, CancellationToken ct)
    {
        try
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            var health = await adapter.CheckHealthAsync(ct).ConfigureAwait(false);

            if (health is { Ok: true, Quota: null })
            {
                // Not every adapter fills Quota in from CheckHealthAsync (DS §5 makes it optional there);
                // ask explicitly rather than leaving capacity to go stale forever.
                var quota = await adapter.GetQuotaAsync(ct).ConfigureAwait(false);
                return health with { Quota = quota };
            }

            return health;
        }
        catch (StorageException ex)
        {
            return new HealthResult(false, ex.Message, null);
        }
    }
}
