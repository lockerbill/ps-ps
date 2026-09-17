using System.Text.Json;
using System.Text.Json.Nodes;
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
        group.MapPatch("/{id}", PatchAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("PatchPartition");
        group.MapPost("/{id}/health", CheckHealthAsync).RequireAuthorization(ScopePolicies.Admin).WithName("CheckPartitionHealth");
        group.MapPost("/{id}/rescan", RescanAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("RescanPartition");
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

        // An `oauth` block turns this into the callback half of the flow POST /v1/partitions/oauth/start
        // began (FS §4.2): the server consumes the state, exchanges the code and fills in config.refreshToken
        // before running the same AddAsync path every other provider takes.
        var partition = body.OAuth is { } oauth
            ? await CreateWithOAuthAsync(partitionService, create, oauth, ct).ConfigureAwait(false)
            : await partitionService.AddAsync(create, ct).ConfigureAwait(false);

        return Results.Json(ToJson(partitionService, partition), statusCode: StatusCodes.Status201Created);
    }

    private static Task<Partition> CreateWithOAuthAsync(
        PartitionService partitionService,
        PartitionCreate create,
        OAuthCompleteRequest oauth,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(oauth.State) || string.IsNullOrEmpty(oauth.Code))
        {
            throw new ValidationException("'oauth.state' and 'oauth.code' are required.");
        }

        return partitionService.AddWithOAuthAsync(create, oauth.State, oauth.Code, ct);
    }

    /// <summary><c>PATCH /v1/partitions/{id}</c> (FS §4.1–4.2). The body is bound as a raw
    /// <see cref="JsonObject"/> rather than a record because <c>capacityOverrideBytes</c> has three states —
    /// absent (leave the override alone), <c>null</c> (clear it) and a number — and a record property of any
    /// nullable type collapses the first two into the same value. Reading the object directly also makes
    /// "unknown fields are ignored" the natural behaviour.</summary>
    private static async Task<IResult> PatchAsync(
        string id,
        JsonObject? body,
        HttpContext http,
        PartitionService partitionService,
        CancellationToken ct)
    {
        if (body is null)
        {
            throw new ValidationException("a JSON object body is required.");
        }

        var patch = new PartitionPatch(
            ReadString(body, "name"),
            ReadState(body),
            ReadInt32(body, "priority"),
            ReadTags(body),
            ReadInteger(body, "headroomBytes"),
            ReadNumber(body, "headroomPercent"),
            ReadCapacityOverride(body));

        var update = await partitionService.UpdateAsync(id, patch, ct).ConfigureAwait(false);

        // A patch that set `draining` started a job, and the caller needs its id to follow the drain. NOT
        // `Location`: this is a 200 describing the partition, and a Location header would read as a redirect
        // to something else (FS §13).
        if (update.DrainJob is { } drain)
        {
            http.Response.Headers["X-Psps-Job"] = drain.Id;
        }

        return Results.Ok(ToJson(partitionService, update.Partition));
    }

    /// <summary><c>POST /v1/partitions/{id}/health</c> (FS §4.3): runs one check now and returns the partition
    /// as stored after it. A provider failure is a healthy 200 whose <c>health.ok</c> is false — the check
    /// answering "no" is not the request failing.</summary>
    private static async Task<IResult> CheckHealthAsync(
        string id,
        IHealthProbe healthProbe,
        PartitionService partitionService,
        CancellationToken ct)
    {
        var partition = await healthProbe.CheckAsync(id, ct).ConfigureAwait(false);
        return Results.Ok(ToJson(partitionService, partition));
    }

    /// <summary><c>POST /v1/partitions/{id}/rescan</c> (FS §4.4, §11): reconciles the partition's provider
    /// tree with the index. Admin, because it reads every object on the account and can rewrite index rows
    /// all over it — and a long job, so it answers <c>202</c> with the job row the way every other
    /// long-running operation does. Its <c>result</c> carries the counts.</summary>
    private static async Task<IResult> RescanAsync(
        string id,
        RescanRequestJson? body,
        PartitionService partitionService,
        CancellationToken ct)
    {
        var job = await partitionService
            .RescanAsync(id, body?.AdoptMissingAsDeleted ?? false, ct)
            .ConfigureAwait(false);

        return Results.Accepted($"/v1/jobs/{job.Id}", JobsEndpoints.ToJson(job));
    }

    private static async Task<IResult> DeleteAsync(string id, bool? force, PartitionService partitionService, CancellationToken ct)
    {
        await partitionService.RemoveAsync(id, force ?? false, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static PartitionJson ToJson(PartitionService partitionService, Partition partition) =>
        PartitionJson.From(partition, partitionService.Redact(partition));

    // ---- PATCH body readers: absent stays absent, present-but-wrong-typed is a 400 ----

    private static string? ReadString(JsonObject body, string name) =>
        body.TryGetPropertyValue(name, out var node) && node is not null
            ? node.GetValueKind() == JsonValueKind.String
                ? node.GetValue<string>()
                : throw new ValidationException($"'{name}' must be a string.")
            : null;

    private static long? ReadInteger(JsonObject body, string name)
    {
        if (!body.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.Number || !node.AsValue().TryGetValue<long>(out var value))
        {
            throw new ValidationException($"'{name}' must be an integer.");
        }

        return value;
    }

    private static int? ReadInt32(JsonObject body, string name)
    {
        if (!body.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.Number || !node.AsValue().TryGetValue<int>(out var value))
        {
            throw new ValidationException($"'{name}' must be a 32-bit integer.");
        }

        return value;
    }

    private static double? ReadNumber(JsonObject body, string name)
    {
        if (!body.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.Number || !node.AsValue().TryGetValue<double>(out var value))
        {
            throw new ValidationException($"'{name}' must be a number.");
        }

        return value;
    }

    private static IReadOnlyList<string>? ReadTags(JsonObject body)
    {
        if (!body.TryGetPropertyValue("tags", out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonArray array)
        {
            throw new ValidationException("'tags' must be an array of strings.");
        }

        var tags = new List<string>(array.Count);
        foreach (var element in array)
        {
            if (element is null || element.GetValueKind() != JsonValueKind.String)
            {
                throw new ValidationException("'tags' must be an array of strings.");
            }

            tags.Add(element.GetValue<string>());
        }

        return tags;
    }

    private static PartitionState? ReadState(JsonObject body) => ReadString(body, "state") switch
    {
        null => null,
        "active" => PartitionState.Active,
        "readonly" => PartitionState.ReadOnly,
        "disabled" => PartitionState.Disabled,
        // `draining` is accepted here and enqueues the drain job (FS §4.2, §9). `unreachable` is parsed but
        // refused by PartitionService, which owns the one "only health checks set that" message.
        "draining" => PartitionState.Draining,
        "unreachable" => PartitionState.Unreachable,
        var other => throw new ValidationException($"'state' must be one of active, readonly, draining, disabled (got '{other}')."),
    };

    /// <summary>The three-state read: absent → <see cref="Optional{T}.None"/> (leave the stored override
    /// alone), JSON <c>null</c> → present-with-null (clear it), a number → set it.</summary>
    private static Optional<long?> ReadCapacityOverride(JsonObject body)
    {
        if (!body.TryGetPropertyValue("capacityOverrideBytes", out var node))
        {
            return Optional<long?>.None;
        }

        if (node is null)
        {
            return Optional<long?>.Some(null);
        }

        if (node.GetValueKind() != JsonValueKind.Number || !node.AsValue().TryGetValue<long>(out var value))
        {
            throw new ValidationException("'capacityOverrideBytes' must be an integer or null.");
        }

        return Optional<long?>.Some(value);
    }
}
