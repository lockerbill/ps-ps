using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

public static class PartitionsEndpoints
{
    public static IEndpointRouteBuilder MapPartitionsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/partitions").WithTags("partitions");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("ListPartitions");
        group.MapGet("/{id}", GetAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("GetPartition");
        group.MapPost("/", CreateAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("CreatePartition");
        group.MapDelete("/{id}", DeleteAsync).RequireAuthorization(ScopePolicies.Admin).WithName("DeletePartition");

        return app;
    }

    private static async Task<IResult> ListAsync(PartitionService partitionService, CancellationToken ct)
    {
        var partitions = await partitionService.ListAsync(ct).ConfigureAwait(false);
        return Results.Ok(partitions.Select(p => ToJson(partitionService, p)).ToList());
    }

    private static async Task<IResult> GetAsync(string id, PartitionService partitionService, CancellationToken ct)
    {
        var partition = await partitionService.GetAsync(id, ct).ConfigureAwait(false);
        return Results.Ok(ToJson(partitionService, partition));
    }

    private static async Task<IResult> CreateAsync(
        PartitionCreateRequest? body,
        PartitionService partitionService,
        IAdapterRegistry adapters,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Name) || string.IsNullOrEmpty(body.Provider))
        {
            throw new ValidationException("'name' and 'provider' are required.");
        }

        // A partition can only name a provider this build actually registered a factory for (today: localfs;
        // s3/gdrive/onedrive/dropbox as their milestones land). PartitionService would refuse an unknown one
        // too, but this says so before any config validation noise.
        if (!adapters.Factories.ContainsKey(body.Provider))
        {
            throw new ValidationException($"provider '{body.Provider}' is not available in this build");
        }

        var config = body.Config ?? [];
        var create = new PartitionCreate(body.Name, body.Provider, body.Root, config, body.Tags, body.Priority);
        var partition = await partitionService.AddAsync(create, ct).ConfigureAwait(false);
        return Results.Json(ToJson(partitionService, partition), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> DeleteAsync(string id, bool? force, PartitionService partitionService, CancellationToken ct)
    {
        await partitionService.RemoveAsync(id, force ?? false, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static PartitionJson ToJson(PartitionService partitionService, Partition partition) =>
        PartitionJson.From(partition, partitionService.Redact(partition));
}
