using System.Text.Json.Nodes;
using Psps.Core.Domain;
using Psps.Server.Api.Json;

namespace Psps.Server.Api.Rest;

// ---- Request bodies ----

public sealed record MoveCopyRequest(string? From, string? To, bool? Overwrite);

public sealed record FolderCreateRequest(string? Path);

public sealed record PartitionCreateRequest(string? Name, string? Provider, string? Root, JsonObject? Config, List<string>? Tags, int? Priority);

public sealed record ApiKeyCreateRequest(string? Name, string? Scope);

// ---- Shared response shapes (contracts.md "REST shapes") ----

public sealed record ListResponseJson(IReadOnlyList<NodeJson> Items, string? NextCursor);

public sealed record PartitionHealthJson(bool Ok, DateTimeOffset? CheckedAt, string? Error, bool AuthFailure);

public sealed record PartitionJson(
    string Id,
    string Name,
    string Provider,
    string Root,
    string State,
    long? CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long? ProviderUsedBytes,
    long HeadroomBytes,
    double HeadroomPercent,
    int Priority,
    IReadOnlyList<string> Tags,
    JsonObject Config,
    PartitionHealthJson Health,
    bool Drained,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PartitionJson From(Partition partition, JsonObject redactedConfig)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(redactedConfig);

        return new PartitionJson(
            partition.Id,
            partition.Name,
            partition.Provider,
            partition.Root,
            ToStateText(partition.State),
            partition.CapacityBytes,
            partition.UsedBytes,
            partition.ReservedBytes,
            partition.ProviderUsedBytes,
            partition.HeadroomBytes,
            partition.HeadroomPercent,
            partition.Priority,
            partition.Tags,
            redactedConfig,
            new PartitionHealthJson(partition.HealthOk, partition.HealthCheckedAt, partition.HealthError, partition.AuthFailure),
            partition.Drained,
            partition.CreatedAt,
            partition.UpdatedAt);
    }

    public static string ToStateText(PartitionState state) => state switch
    {
        PartitionState.Active => "active",
        PartitionState.ReadOnly => "readonly",
        PartitionState.Draining => "draining",
        PartitionState.Disabled => "disabled",
        PartitionState.Unreachable => "unreachable",
        _ => state.ToString().ToLowerInvariant(),
    };
}

public sealed record ApiKeyJson(
    string Id,
    string Name,
    string Prefix,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    string? Token = null);

public sealed record StatusTotalsJson(long CapacityBytes, long UsedBytes, long? FreeBytes, int Partitions);

public sealed record StatusPartitionJson(
    string Id,
    string Name,
    string Provider,
    string State,
    long? CapacityBytes,
    long UsedBytes,
    long? FreeBytes,
    PartitionHealthJson Health);

public sealed record StatusJson(string Version, StatusTotalsJson Totals, IReadOnlyList<StatusPartitionJson> Partitions);

// ---- Error envelope (FS §15) ----

public sealed record ErrorBodyJson(string Code, string Message, IReadOnlyDictionary<string, object?>? Details, string RequestId);

public sealed record ErrorEnvelopeJson(ErrorBodyJson Error);

// ---- Shared endpoint plumbing ----

/// <summary>Rejects a request whose declared Content-Length exceeds the 1 MiB JSON-body cap (DS §9.4) with a
/// 413 in the FS §15 envelope, before the body is ever bound/read.</summary>
internal sealed class JsonBodySizeLimitFilter : IEndpointFilter
{
    private const long MaxBytes = 1_048_576;

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var request = context.HttpContext.Request;
        if (request.ContentLength is { } length && length > MaxBytes)
        {
            var body = new ErrorEnvelopeJson(new ErrorBodyJson("Validation", "request body exceeds 1 MiB", null, context.HttpContext.TraceIdentifier));
            return ValueTask.FromResult<object?>(Results.Json(body, PspsJsonOptions.Web, statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        return next(context);
    }
}

internal static class EndpointFilterExtensions
{
    /// <summary>Applies <see cref="JsonBodySizeLimitFilter"/> to an endpoint that binds a JSON request body.</summary>
    public static RouteHandlerBuilder WithJsonBodyLimit(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter<JsonBodySizeLimitFilter>();
}
