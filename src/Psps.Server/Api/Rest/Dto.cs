using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Psps.Core.Domain;

namespace Psps.Server.Api.Rest;

// ---- Request bodies ----

public sealed record MoveCopyRequest(string? From, string? To, bool? Overwrite);

public sealed record FolderCreateRequest(string? Path);

/// <summary>Request body for <c>POST /v1/files/link</c> (FS §8.1): point a new node at content the server
/// already stores, identified by its SHA-256 and size.</summary>
public sealed record LinkRequest(string? Path, string? Sha256, long? Size, bool? Overwrite);

public sealed record PartitionCreateRequest(string? Name, string? Provider, string? Root, JsonObject? Config, List<string>? Tags, int? Priority);

public sealed record ApiKeyCreateRequest(string? Name, string? Scope);

// ---- Config (FS §18, DS §12) ----

/// <summary>One entry of <c>GET/PATCH /v1/config</c>: the effective value and where it came from
/// (<c>default</c> | <c>file</c> | <c>env</c> | <c>setting</c>).</summary>
public sealed record ConfigEntryJson(JsonNode? Value, string Source);

// ---- Rules (FS §5.3, §13, contracts.md "Rules API") ----

public sealed record RuleMatchJson(string? PathPrefix, string? PathGlob, IReadOnlyList<string>? Extensions, long? MinSize, long? MaxSize);

public sealed record RuleTargetJson(string? Partition, string? Tag);

public sealed record RuleJson(string Id, int Ordinal, string Name, bool Enabled, RuleMatchJson Match, IReadOnlyList<RuleTargetJson> Targets, string Fallback);

public sealed record RuleSetJson(IReadOnlyList<RuleJson> Rules);

/// <summary>PUT request shape: same as <see cref="RuleJson"/> without <c>id</c>/<c>ordinal</c> — the server
/// assigns both (contracts.md "Rules API").</summary>
public sealed record RuleInputJson(string? Name, bool? Enabled, RuleMatchJson? Match, IReadOnlyList<RuleTargetJson>? Targets, string? Fallback);

public sealed record RulesPutRequest(IReadOnlyList<RuleInputJson>? Rules);

public sealed record EvaluateRuleRefJson(string Id, string Name);

public sealed record EvaluateCandidateJson(PartitionRefJson Partition, long? FreeBytes);

public sealed record EvaluateRejectedJson(PartitionRefJson Partition, string Reason);

public sealed record EvaluateResponseJson(EvaluateRuleRefJson? MatchedRule, IReadOnlyList<EvaluateCandidateJson> Candidates, IReadOnlyList<EvaluateRejectedJson> Rejected);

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
    long? CapacityOverrideBytes,
    long? CapacityShrunkBytes,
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
            partition.CapacityOverrideBytes,
            partition.CapacityShrunkBytes,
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Token = null);

/// <summary>Sums over the partitions whose capacity is known (a partition of unknown capacity contributes its
/// used/reserved bytes but nothing to capacity or free, and is counted in
/// <paramref name="UnknownCapacityPartitions"/> so the numbers can be read honestly).</summary>
public sealed record StatusTotalsJson(
    long CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long? FreeBytes,
    int Partitions,
    int UnknownCapacityPartitions);

public sealed record StatusPartitionJson(
    string Id,
    string Name,
    string Provider,
    string State,
    long? CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long? FreeBytes,
    PartitionHealthJson Health);

public sealed record StatusJson(string Version, StatusTotalsJson Totals, IReadOnlyList<StatusPartitionJson> Partitions);

// ---- Error envelope (FS §15) ----

public sealed record ErrorBodyJson(string Code, string Message, IReadOnlyDictionary<string, object?>? Details, string RequestId);

public sealed record ErrorEnvelopeJson(ErrorBodyJson Error);

// ---- Shared endpoint plumbing ----

internal static class EndpointFilterExtensions
{
    private const int MaxJsonBodyBytes = 1_048_576;

    /// <summary>Caps a JSON-body endpoint at 1 MiB (DS §9.4) via <see cref="IRequestSizeLimitMetadata"/>
    /// endpoint metadata, which <c>RequestDelegateFactory</c> reads and applies to
    /// <c>IHttpMaxRequestBodySizeFeature.MaxRequestBodySize</c> before the request body is read — so it is
    /// enforced by Kestrel as bytes actually arrive, unlike a check against the declared <c>Content-Length</c>
    /// header (which a chunked request need not send at all). Exceeding it makes Kestrel throw a
    /// <see cref="Microsoft.AspNetCore.Http.BadHttpRequestException"/> with <c>StatusCode</c> 413, which
    /// <see cref="Psps.Server.Hosting.PspsExceptionHandler"/> maps to the FS §15 envelope with code
    /// <c>PayloadTooLarge</c>.</summary>
    public static RouteHandlerBuilder WithJsonBodySizeLimit(this RouteHandlerBuilder builder) =>
        builder.WithMetadata(new RequestSizeLimitAttribute(MaxJsonBodyBytes));
}
