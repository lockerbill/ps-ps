using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Psps.Core.Domain;
using Psps.Core.Services;

namespace Psps.Server.Api.Rest;

// ---- Request bodies ----

public sealed record MoveCopyRequest(string? From, string? To, bool? Overwrite);

public sealed record FolderCreateRequest(string? Path);

/// <summary>Request body for <c>POST /v1/files/migrate</c> (FS §9): move one file's content to another
/// partition. <c>toPartition</c> is a partition id or name, the same way every other admin endpoint names
/// one.</summary>
public sealed record MigrateRequest(string? Path, string? ToPartition);

/// <summary>Request body for <c>POST /v1/files/link</c> (FS §8.1): point a new node at content the server
/// already stores, identified by its SHA-256 and size. <c>mtime</c> and <c>contentType</c> are the metadata
/// the NEW node gets; without them it inherits the blob holder's, which for <c>psps sync</c> would make every
/// later run re-hash the linked file. <c>mtime</c> is RFC 3339 text for the same reason as
/// <see cref="UploadBeginRequest"/>'s.</summary>
public sealed record LinkRequest(string? Path, string? Sha256, long? Size, bool? Overwrite, string? Mtime, string? ContentType);

/// <summary>Request body for <c>POST /v1/uploads</c> (FS §6.2). <c>mtime</c> is RFC 3339 text rather than a
/// bound <see cref="DateTimeOffset"/> so a malformed value is a 400 <c>Validation</c> from our own parse
/// rather than a JSON binding failure.</summary>
public sealed record UploadBeginRequest(
    string? Path,
    long? Size,
    string? Sha256,
    string? ContentType,
    string? Mtime,
    string? Partition,
    bool? Overwrite);

/// <summary>Request body for <c>POST /v1/uploads/{id}/complete</c>: the expected whole-object SHA-256, when
/// the client did not already declare one at begin time.</summary>
public sealed record UploadCompleteRequest(string? Sha256);

/// <summary>Response of <c>POST /v1/uploads</c>.</summary>
public sealed record UploadBeginJson(string UploadId, long PartSize, int NextPart, DateTimeOffset ExpiresAt);

/// <summary>Response of <c>PUT /v1/uploads/{id}/parts/{n}</c>. <c>buffered</c> true means the part arrived
/// ahead of its turn and is waiting on disk (DS §6.3), so <c>bytesReceived</c> does not include it yet.</summary>
public sealed record UploadPartJson(int PartNumber, int NextPart, long BytesReceived, bool Buffered);

/// <summary>Response of <c>GET /v1/uploads/{id}</c> and one item of <c>GET /v1/uploads</c>.</summary>
public sealed record UploadStatusJson(
    string UploadId,
    string Path,
    int NextPart,
    long BytesReceived,
    long PartSize,
    DateTimeOffset ExpiresAt,
    long? DeclaredSize);

/// <summary>Response of <c>GET /v1/uploads</c>.</summary>
public sealed record UploadListJson(IReadOnlyList<UploadStatusJson> Items);

/// <summary>Request body for <c>POST /v1/partitions</c>. A body carrying <c>oauth</c> takes the OAuth path
/// (FS §4.2): the server consumes the state, exchanges the code and fills <c>config.refreshToken</c> in
/// itself, so the caller never has to hold a token or the OAuth client secret.</summary>
public sealed record PartitionCreateRequest(
    string? Name,
    string? Provider,
    string? Root,
    JsonObject? Config,
    List<string>? Tags,
    int? Priority,
    OAuthCompleteRequest? OAuth = null);

/// <summary>Request body for <c>POST /v1/partitions/oauth/start</c> (FS §13). <c>clientId</c>/<c>clientSecret</c>
/// are optional: without them the server-wide <c>providers.&lt;kind&gt;.*</c> settings are used.
/// <c>tenant</c> is OneDrive-only (the Entra ID authority a single-tenant or personal-only registration needs;
/// every other provider ignores it) and, like the client id, has to be named here rather than only on the
/// later <c>POST /v1/partitions</c> because the consent URL is built from it before a partition exists.</summary>
public sealed record OAuthStartRequest(string? Provider, string? RedirectUri, string? ClientId, string? ClientSecret, string? Tenant = null);

/// <summary>Request body for <c>POST /v1/partitions/{id}/reauth</c>.</summary>
public sealed record ReauthStartRequest(string? RedirectUri);

/// <summary>The callback half of a flow, as the <c>oauth</c> block of a partition create and as the body of
/// <c>POST /v1/partitions/{id}/reauth/complete</c>: the state the server issued and the authorisation code
/// the provider redirected back with.</summary>
public sealed record OAuthCompleteRequest(string? State, string? Code);

/// <summary>Response of <c>POST /v1/partitions/oauth/start</c> and <c>POST /v1/partitions/{id}/reauth</c>:
/// the URL to open in a browser and the single-use state its callback must echo.</summary>
public sealed record OAuthStartJson(string State, string AuthorizationUrl);

public sealed record ApiKeyCreateRequest(string? Name, string? Scope);

public sealed record S3CredentialCreateRequest(string? Name, string? Scope);

// ---- Config (FS §18, DS §12) ----

/// <summary>One entry of <c>GET/PATCH /v1/config</c>: the effective value and where it came from
/// (<c>default</c> | <c>file</c> | <c>env</c> | <c>setting</c>).</summary>
public sealed record ConfigEntryJson(JsonNode? Value, string Source);

// ---- Jobs (FS §13, §16) ----

/// <summary>A job's <c>progress</c> block; null on a job that has not checkpointed yet.</summary>
public sealed record JobProgressJson(long Done, long Total, long BytesDone, long BytesTotal, string? CurrentItem);

/// <summary>One job row (FS §16). <c>params</c> is the enqueuer's own JSON, passed straight through — job
/// parameters are paths, ids and counts, never secrets. <c>result</c> is the succeeded handler's own report,
/// the same way; it is null for anything that has not succeeded. <c>error</c> carries the failure MESSAGE
/// only.</summary>
public sealed record JobJson(
    string Id,
    string Kind,
    string Status,
    JobProgressJson? Progress,
    JsonElement Params,
    JsonElement? Result,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    bool CancelRequested);

/// <summary>Response of <c>GET /v1/jobs</c>.</summary>
public sealed record JobListJson(IReadOnlyList<JobJson> Items, string? NextCursor);

// ---- Trash (FS §7, §13) ----

/// <summary>Request body for <c>POST /v1/trash/{id}/restore</c>: <c>toPath</c> null restores to the entry's
/// own <c>originalPath</c>, and <c>overwrite</c> lets the restore trash whatever live file is in the way
/// instead of failing with <c>409</c>.</summary>
public sealed record RestoreRequestJson(string? ToPath, bool? Overwrite);

/// <summary>Request body for <c>POST /v1/trash/purge</c>: an ISO-8601 duration (<c>P30D</c>, <c>PT1H</c>,
/// <c>PT0S</c> for everything). Required — see <c>TrashEndpoints.ParseOlderThan</c>.</summary>
public sealed record PurgeRequestJson(string? OlderThan);

/// <summary>Response of <c>POST /v1/trash/purge</c>: how many entries actually went.</summary>
public sealed record PurgeResultJson(int Purged);

/// <summary>One trash entry (FS §7). <c>id</c> is the trashed node's id — what the restore and purge routes
/// take. <c>holder</c> is true when this entry's own trash slot holds the physical object, which with dedup
/// (FS §8) is at most one of the entries sharing a blob; the others are references, and purging one of those
/// only drops a reference.</summary>
public sealed record TrashEntryJson(
    string Id,
    string OriginalPath,
    string Name,
    long Size,
    string? Sha256,
    DateTimeOffset TrashedAt,
    string Reason,
    PartitionRefJson? Partition,
    string? BlobId,
    int RefCount,
    bool Holder)
{
    public static TrashEntryJson From(TrashEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var node = entry.Node;
        return new TrashEntryJson(
            Id: node.Id,
            OriginalPath: node.TrashOriginalPath ?? node.Path,
            Name: node.Name,
            Size: node.Size,
            Sha256: entry.Blob?.Sha256,
            // Every row TrashService produces has a trashed_at; UpdatedAt is the honest fallback for a row an
            // older build (or a rescan that could not read a sidecar) left without one.
            TrashedAt: node.TrashedAt ?? node.UpdatedAt,
            Reason: node.TrashReason ?? TrashReasons.Delete,
            Partition: entry.Partition is null ? null : new PartitionRefJson(entry.Partition.Id, entry.Partition.Name),
            BlobId: node.BlobId,
            RefCount: entry.Blob?.RefCount ?? 0,
            Holder: node.TrashProviderRef is not null);
    }
}

/// <summary>Response of <c>GET /v1/trash</c>.</summary>
public sealed record TrashListJson(IReadOnlyList<TrashEntryJson> Items, string? NextCursor);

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

// ---- Rebalance (FS §9, §13) ----

/// <summary>Request body for <c>POST /v1/rebalance/plan</c>: <c>mode</c> is <c>rules</c> or <c>even</c>, and
/// <c>dryRun</c> true computes the plan without storing it, so there is nothing to apply and nothing to
/// expire.</summary>
public sealed record RebalancePlanRequest(string? Mode, bool? DryRun);

/// <summary>Request body for <c>POST /v1/rebalance/apply</c>.</summary>
public sealed record RebalanceApplyRequest(string? PlanId);

/// <summary>One planned move. <c>from</c>/<c>to</c> are partition IDS: a plan outlives a rename.</summary>
public sealed record RebalanceMoveJson(string BlobId, string From, string To, long Size);

/// <summary>A plan (FS §9). <c>id</c> and <c>expiresAt</c> are null for a dry run; <c>appliedJobId</c> names
/// the <c>rebalance</c> job the plan became, once it has.</summary>
public sealed record RebalancePlanJson(
    string? Id,
    string Mode,
    IReadOnlyList<RebalanceMoveJson> Moves,
    long EstimatedBytes,
    DateTimeOffset? ExpiresAt,
    string? AppliedJobId);

/// <summary>Request body for <c>POST /v1/partitions/{id}/rescan</c> (FS §11). <c>adoptMissingAsDeleted</c>
/// absent or false leaves a file whose object has vanished listed and flagged; true hides it from listings
/// instead. The body itself is optional — a bare rescan is the common case.</summary>
public sealed record RescanRequestJson(bool? AdoptMissingAsDeleted);

// ---- Integrity (FS §8.2, §13) ----

/// <summary>Request body for <c>POST /v1/integrity/scrub</c>. <c>level</c> is <c>metadata</c> or
/// <c>full</c>; <c>partition</c> is a partition id or name (absent = every partition); <c>samplePercent</c>
/// (0–100) applies to a full scrub only.</summary>
public sealed record ScrubRequestJson(string? Level, string? Partition, double? SamplePercent);

/// <summary>One row of <c>GET /v1/integrity/issues</c>. <c>paths</c> holds every reference to the damaged
/// blob — live paths as they are, a trashed one as the path it used to have marked <c>(trash)</c> — because
/// a blob id names nothing an operator can go and look at.</summary>
public sealed record IntegrityIssueJson(
    string BlobId,
    string Sha256,
    long Size,
    PartitionRefJson? Partition,
    string VerifyStatus,
    string? VerifyDetail,
    DateTimeOffset? LastVerifiedAt,
    IReadOnlyList<string> Paths)
{
    public static IntegrityIssueJson From(IntegrityIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);

        return new IntegrityIssueJson(
            issue.Blob.Id,
            issue.Blob.Sha256,
            issue.Blob.Size,
            issue.Partition is null ? null : new PartitionRefJson(issue.Partition.Id, issue.Partition.Name),
            NodeJson.ToIntegrityText(issue.Blob.VerifyStatus),
            issue.Blob.VerifyDetail,
            issue.Blob.LastVerifiedAt,
            issue.Paths);
    }
}

public sealed record IntegrityIssuesJson(IReadOnlyList<IntegrityIssueJson> Items, string? NextCursor);

// ---- Index snapshots (FS §11) ----

/// <summary>One row of <c>GET /v1/index/snapshots</c>. <see cref="Partition"/> is null only for a snapshot
/// whose partition has since been removed — the copy may well still be on the provider, and the name is what
/// a restore needs.</summary>
public sealed record IndexSnapshotJson(
    string Id,
    string Name,
    PartitionRefJson? Partition,
    long Size,
    DateTimeOffset CreatedAt);

/// <summary>The <c>integrity</c> block of <c>GET /v1/status</c> (FS §13): how many blobs carry each
/// verification verdict, zeroes included.</summary>
public sealed record IntegrityCountsJson(int Ok, int Missing, int SizeMismatch, int HashMismatch, int Unverifiable)
{
    public static IntegrityCountsJson From(IntegrityCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);

        return new IntegrityCountsJson(
            counts.Ok, counts.Missing, counts.SizeMismatch, counts.HashMismatch, counts.Unverifiable);
    }
}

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

/// <summary>One item of <c>GET /v1/auth/s3</c>, and — with <c>secretAccessKey</c> set — the 201 body of
/// <c>POST /v1/auth/s3</c>. The secret is returned exactly once, at creation (FS §12.2).</summary>
public sealed record S3CredentialJson(
    string Id,
    string Name,
    string AccessKeyId,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretAccessKey = null);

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

public sealed record StatusJson(
    string Version,
    StatusTotalsJson Totals,
    IReadOnlyList<StatusPartitionJson> Partitions,
    IntegrityCountsJson Integrity);

// ---- Shares (FS §10) ----

/// <summary>Request body for <c>POST /v1/shares</c> (FS §10). Exactly one of <c>expiresIn</c> (an ISO-8601
/// duration, <c>P7D</c>) and <c>expiresAt</c> (RFC 3339) must be given. Both are text rather than bound
/// types so a malformed value is a 400 <c>Validation</c> naming the field, the same way
/// <see cref="UploadBeginRequest"/>'s <c>mtime</c> is.
///
/// <para><c>password</c> is named so <c>LogRedaction</c> masks it: it is never logged, never stored in the
/// clear and never echoed back.</para></summary>
public sealed record CreateShareRequestJson(
    string? Path,
    string? ExpiresIn,
    string? ExpiresAt,
    int? MaxDownloads,
    string? Password);

/// <summary>Response of <c>POST /v1/shares</c> — the ONE place the share token is ever returned (FS §10).
/// It is inside <c>url</c>; nothing else in the API ever gives it out again, and the server stores only its
/// SHA-256.</summary>
public sealed record CreatedShareJson(
    string Id,
    string Url,
    DateTimeOffset ExpiresAt,
    string Path,
    int? MaxDownloads,
    bool HasPassword);

/// <summary>One share as <c>GET /v1/shares</c> and <c>DELETE /v1/shares/{id}</c> report it. Deliberately
/// carries NO token and NO url: the token is unrecoverable after creation, so a leaked list is not a leaked
/// set of links. <c>path</c> is null when the share is <c>dangling</c> — the node it points at is trashed,
/// missing or no longer a file, and where the file USED to live is not something a dead link should keep
/// advertising (FS §10). The decision is made here and not in <c>ShareService</c>, which deliberately keeps
/// the node on <c>ShareInfo</c> so each presentation layer can choose for itself.</summary>
public sealed record ShareJson(
    string Id,
    string NodeId,
    string? Path,
    string State,
    DateTimeOffset ExpiresAt,
    int? MaxDownloads,
    int Downloads,
    bool HasPassword,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastAccessAt)
{
    public static ShareJson From(ShareInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var share = info.Share;
        return new ShareJson(
            share.Id,
            share.NodeId,
            info.State == ShareState.Dangling ? null : info.Node?.Path,
            ToStateText(info.State),
            share.ExpiresAt,
            share.MaxDownloads,
            share.Downloads,
            share.PasswordHash is not null,
            share.CreatedAt,
            share.RevokedAt,
            share.LastAccessAt);
    }

    public static string ToStateText(ShareState state) => state switch
    {
        ShareState.Active => "active",
        ShareState.Expired => "expired",
        ShareState.Revoked => "revoked",
        ShareState.Exhausted => "exhausted",
        ShareState.Dangling => "dangling",
        _ => state.ToString().ToLowerInvariant(),
    };
}

/// <summary>Response of <c>GET /v1/shares</c>.</summary>
public sealed record SharePageJson(IReadOnlyList<ShareJson> Items, string? NextCursor);

// ---- Error envelope (FS §15) ----

public sealed record ErrorBodyJson(string Code, string Message, IReadOnlyDictionary<string, object?>? Details, string RequestId);

public sealed record ErrorEnvelopeJson(ErrorBodyJson Error);

// ---- Shared endpoint plumbing ----

/// <summary>The admin-scope checks endpoints make for themselves, for the flags that need a stronger scope
/// than the route's own policy (<c>DELETE /v1/files?permanent=true</c>, <c>GET /v1/uploads?all=true</c>).
/// They go through the same scope check the authorization policies use
/// (<see cref="Psps.Server.Hosting.ScopeRequirement.IsSatisfiedBy"/>, DS §13), so there is one.</summary>
internal static class ScopeGuards
{
    public static bool HasAdminScope(System.Security.Claims.ClaimsPrincipal user) =>
        Psps.Server.Hosting.ScopeRequirement.IsSatisfiedBy(user, ApiScope.Admin);

    public static IResult Forbidden(HttpContext http, string requiredScope)
    {
        ArgumentNullException.ThrowIfNull(http);

        var body = new ErrorEnvelopeJson(new ErrorBodyJson("Forbidden", $"scope {requiredScope} required", null, http.TraceIdentifier));
        return Results.Json(body, Api.Json.PspsJsonOptions.Web, statusCode: StatusCodes.Status403Forbidden);
    }
}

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
