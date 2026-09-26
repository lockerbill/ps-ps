using System.Reflection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Services;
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

    private static async Task<IResult> GetAsync(IPartitionRepository partitions, IntegrityService integrity, CancellationToken ct)
    {
        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);

        long totalCapacity = 0;
        long totalUsed = 0;
        long totalReserved = 0;
        long totalFree = 0;
        var unknownCapacity = 0;
        var items = new List<StatusPartitionJson>(all.Count);

        foreach (var partition in all)
        {
            var capacity = partition.EffectiveCapacityBytes();
            var free = FreeBytes(partition);

            if (capacity is not null)
            {
                totalCapacity += capacity.Value;
                totalFree += free!.Value;
            }
            else
            {
                unknownCapacity++;
            }

            totalUsed += partition.UsedBytes;
            totalReserved += partition.ReservedBytes;

            items.Add(new StatusPartitionJson(
                partition.Id,
                partition.Name,
                partition.Provider,
                PartitionJson.ToStateText(partition.State),
                capacity,
                partition.UsedBytes,
                partition.ReservedBytes,
                free,
                new PartitionHealthJson(partition.HealthOk, partition.HealthCheckedAt, partition.HealthError, partition.AuthFailure)));
        }

        var totals = new StatusTotalsJson(totalCapacity, totalUsed, totalReserved, totalFree, all.Count, unknownCapacity);
        var counts = await integrity.CountsAsync(ct).ConfigureAwait(false);
        return Results.Ok(new StatusJson(GetVersion(), totals, items, IntegrityCountsJson.From(counts)));
    }

    /// <summary>What a partition can still take, or null while its capacity is unknown — the one definition
    /// both this endpoint and the <c>psps_partition_free_bytes</c> gauge report (DS §13). Same arithmetic
    /// placement uses (PartitionSnapshot.FreeBytes / ReservationService.HeadroomBytesFor): capacity =
    /// PartitionCapacity.EffectiveCapacityBytes, free = capacity - used - reserved - headroom. Clamped at
    /// zero because "free" is what could still be written, and a partition whose headroom currently exceeds
    /// its remaining space has none — not a negative amount of it.</summary>
    internal static long? FreeBytes(Partition partition)
    {
        var capacity = partition.EffectiveCapacityBytes();
        return capacity is null
            ? null
            : Math.Max(0, capacity.Value - partition.UsedBytes - partition.ReservedBytes - ReservationService.HeadroomBytesFor(partition));
    }

    /// <summary>The release version (M11.8, ADR-0029): the assembly's informational version, with any
    /// <c>+&lt;sourcerevisionid&gt;</c> suffix the .NET SDK appends for a build taken inside a git checkout
    /// stripped off, so this endpoint reports a clean semantic version for programmatic callers, never a
    /// build-diagnostic string. Every release-shaped publish (the CLI matrix, deploy/Dockerfile,
    /// VersionTests.cs's Release fact) already turns that suffix off at the source
    /// (<c>IncludeSourceRevisionInInformationalVersion=false</c>, fix round 1, fold-in a), so this strip has
    /// nothing to do there; it matters for an ordinary local dev build (`dotnet run … -- serve`, no such
    /// override), where the suffix is still present and still useful on `psps --version`
    /// (System.CommandLine's own default, left as-is) but not wanted here.</summary>
    private static string GetVersion()
    {
        var informational = typeof(StatusEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(StatusEndpoints).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        var plusIndex = informational.IndexOf('+', StringComparison.Ordinal);
        return plusIndex < 0 ? informational : informational[..plusIndex];
    }
}
