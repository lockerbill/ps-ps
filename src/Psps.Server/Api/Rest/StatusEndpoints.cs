using System.Reflection;
using Psps.Core.Abstractions.Index;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

public static class StatusEndpoints
{
    public static IEndpointRouteBuilder MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/v1/status", GetAsync)
            .RequireAuthorization(ScopePolicies.ReadOnly)
            .WithName("GetStatus")
            .WithTags("status");

        return app;
    }

    private static async Task<IResult> GetAsync(IPartitionRepository partitions, CancellationToken ct)
    {
        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);

        long totalCapacity = 0;
        long totalUsed = 0;
        long totalFree = 0;
        var items = new List<StatusPartitionJson>(all.Count);

        foreach (var partition in all)
        {
            // capacity/free per contracts.md "REST shapes": capacity = override ?? reported; free = capacity
            // - used - reserved, null when capacity is unknown; totals sum only the partitions whose capacity
            // is known.
            var capacity = partition.CapacityOverrideBytes ?? partition.CapacityBytes;
            long? free = capacity is null ? null : capacity.Value - partition.UsedBytes - partition.ReservedBytes;

            if (capacity is not null)
            {
                totalCapacity += capacity.Value;
                totalFree += free!.Value;
            }

            totalUsed += partition.UsedBytes;

            items.Add(new StatusPartitionJson(
                partition.Id,
                partition.Name,
                partition.Provider,
                PartitionJson.ToStateText(partition.State),
                capacity,
                partition.UsedBytes,
                free,
                new PartitionHealthJson(partition.HealthOk, partition.HealthCheckedAt, partition.HealthError, partition.AuthFailure)));
        }

        var totals = new StatusTotalsJson(totalCapacity, totalUsed, totalFree, all.Count);
        return Results.Ok(new StatusJson(GetVersion(), totals, items));
    }

    private static string GetVersion() =>
        typeof(StatusEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(StatusEndpoints).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";
}
