using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Services;

namespace Psps.Client;

/// <summary>Mirrors the server's <c>PartitionRefJson</c> (Psps.Server.Api.Rest.NodeJson).</summary>
public sealed record PartitionRefModel(string Id, string Name);

/// <summary>Mirrors the server's Node JSON exactly (FS §13, Psps.Server.Api.Rest.NodeJson).</summary>
public sealed record NodeModel(
    string Path,
    string Name,
    string Kind,
    long Size,
    string? Sha256,
    string? Md5,
    string? Etag,
    string? ContentType,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    PartitionRefModel? Partition,
    string? BlobId,
    bool Canonical,
    int RefCount,
    string Integrity,
    string State);

/// <summary>Mirrors <c>ListResponseJson</c>: <c>{ items, nextCursor }</c>.</summary>
public sealed record PageModel<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Mirrors <c>PartitionHealthJson</c>.</summary>
public sealed record PartitionHealthModel(bool Ok, DateTimeOffset? CheckedAt, string? Error, bool AuthFailure);

/// <summary>Mirrors <c>PartitionJson</c>.</summary>
public sealed record PartitionModel(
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
    PartitionHealthModel Health,
    bool Drained,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Request body for <c>POST /v1/partitions</c>.</summary>
public sealed record PartitionCreateModel(
    string Name,
    string Provider,
    string? Root,
    JsonObject Config,
    IReadOnlyList<string>? Tags,
    int? Priority);

/// <summary>Request body for <c>PATCH /v1/partitions/{id}</c> (FS §4.1–4.2). Null means "leave alone" for
/// every field; <see cref="CapacityOverrideBytes"/> uses <see cref="Optional{T}"/> because clearing the
/// override (sending JSON <c>null</c>) and not touching it (omitting the field) are different requests.</summary>
public sealed record PartitionPatchModel(
    string? Name = null,
    string? State = null,
    int? Priority = null,
    IReadOnlyList<string>? Tags = null,
    long? HeadroomBytes = null,
    double? HeadroomPercent = null,
    Optional<long?> CapacityOverrideBytes = default);

/// <summary>Mirrors <c>OAuthStartJson</c>, the answer to <c>POST /v1/partitions/oauth/start</c> and
/// <c>POST /v1/partitions/{id}/reauth</c> (FS §13, DS §7.3): the provider consent URL to open in a browser
/// and the single-use state the loopback callback must echo back.</summary>
public sealed record OAuthStartModel(string State, string AuthorizationUrl);

// ---- Resumable uploads (FS §6.2) ----

/// <summary>Request body for <c>POST /v1/uploads</c>. <see cref="Size"/> null means the length is not known
/// up front (the server then reserves nothing — FS §5.5); <see cref="Sha256"/> is verified by the server at
/// complete time.</summary>
public sealed record BeginUploadModel(
    string Path,
    long? Size = null,
    string? Sha256 = null,
    string? ContentType = null,
    DateTimeOffset? Mtime = null,
    string? Partition = null,
    bool Overwrite = false);

/// <summary>Mirrors <c>UploadBeginJson</c>: the session the server opened.</summary>
public sealed record UploadBeginModel(string UploadId, long PartSize, int NextPart, DateTimeOffset ExpiresAt);

/// <summary>Mirrors <c>UploadPartJson</c>. <see cref="Buffered"/> true means the part arrived early and is
/// waiting behind the one the session still expects, so <see cref="BytesReceived"/> excludes it.</summary>
public sealed record UploadPartModel(int PartNumber, int NextPart, long BytesReceived, bool Buffered);

/// <summary>Mirrors <c>UploadStatusJson</c>: where a session stands, and therefore where to resume it.</summary>
public sealed record UploadStatusModel(
    string UploadId,
    string Path,
    int NextPart,
    long BytesReceived,
    long PartSize,
    DateTimeOffset ExpiresAt,
    long? DeclaredSize);

/// <summary>Mirrors <c>UploadListJson</c>.</summary>
public sealed record UploadListModel(IReadOnlyList<UploadStatusModel> Items);

/// <summary>Mirrors <c>ConfigEntryJson</c>: one entry of <c>GET/PATCH /v1/config</c>.</summary>
public sealed record ConfigEntryModel(JsonElement Value, string Source);

/// <summary>Mirrors <c>ApiKeyJson</c> without the one-time <c>token</c> field (never present after creation).</summary>
public sealed record ApiKeyModel(
    string Id,
    string Name,
    string Prefix,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt);

/// <summary>Result of <c>POST /v1/auth/keys</c>: the key row plus the one-time plaintext token.</summary>
public sealed record CreatedKeyModel(ApiKeyModel Key, string Token);

/// <summary>Wire shape for the create-key response only, which additionally carries <c>token</c> — kept
/// internal so callers can never accidentally hold onto a model type that might carry a token.</summary>
internal sealed record ApiKeyWireModel(
    string Id,
    string Name,
    string Prefix,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    string? Token)
{
    public ApiKeyModel ToModel() => new(Id, Name, Prefix, Scope, CreatedAt, LastUsedAt, RevokedAt);
}

/// <summary>Mirrors <c>S3CredentialJson</c> without the one-time <c>secretAccessKey</c> field (never present
/// after creation).</summary>
public sealed record S3CredentialModel(
    string Id,
    string Name,
    string AccessKeyId,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt);

/// <summary>Result of <c>POST /v1/auth/s3</c>: the credential row plus the one-time secret access key.</summary>
public sealed record CreatedS3CredentialModel(S3CredentialModel Credential, string SecretAccessKey);

/// <summary>Wire shape for the create-credential response only, which additionally carries
/// <c>secretAccessKey</c> — kept internal so callers can never accidentally hold onto a model type that might
/// carry a secret.</summary>
internal sealed record S3CredentialWireModel(
    string Id,
    string Name,
    string AccessKeyId,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    string? SecretAccessKey)
{
    public S3CredentialModel ToModel() => new(Id, Name, AccessKeyId, Scope, CreatedAt, LastUsedAt, RevokedAt);
}

/// <summary>Mirrors <c>StatusTotalsJson</c>.</summary>
public sealed record StatusTotalsModel(
    long CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long? FreeBytes,
    int Partitions,
    int UnknownCapacityPartitions);

/// <summary>Mirrors <c>StatusPartitionJson</c>.</summary>
public sealed record StatusPartitionModel(
    string Id,
    string Name,
    string Provider,
    string State,
    long? CapacityBytes,
    long UsedBytes,
    long ReservedBytes,
    long? FreeBytes,
    PartitionHealthModel Health);

/// <summary>Mirrors <c>IntegrityCountsJson</c> (FS §8.2, §13): how many blobs carry each verification
/// verdict, zeroes included.</summary>
public sealed record IntegrityCountsModel(int Ok, int Missing, int SizeMismatch, int HashMismatch, int Unverifiable);

/// <summary>Mirrors <c>StatusJson</c>.</summary>
public sealed record StatusModel(
    string Version,
    StatusTotalsModel Totals,
    IReadOnlyList<StatusPartitionModel> Partitions,
    IntegrityCountsModel Integrity);

/// <summary>Mirrors the FS §15 error envelope's inner <c>error</c> object.</summary>
public sealed record ErrorEnvelope(ErrorBodyModel Error);

/// <summary>Mirrors <c>ErrorBodyJson</c>.</summary>
public sealed record ErrorBodyModel(string Code, string Message, System.Text.Json.JsonElement? Details, string RequestId);

// ---- Rules (FS §5.3, §13; contracts.md "Rules API") ----

/// <summary>Mirrors <c>RuleMatchJson</c>.</summary>
public sealed record RuleMatchModel(string? PathPrefix, string? PathGlob, IReadOnlyList<string>? Extensions, long? MinSize, long? MaxSize);

/// <summary>Mirrors <c>RuleTargetJson</c>: exactly one of <see cref="Partition"/>/<see cref="Tag"/> is set.</summary>
public sealed record RuleTargetModel(string? Partition, string? Tag);

/// <summary>Mirrors <c>RuleJson</c>. <see cref="Id"/> and <see cref="Ordinal"/> are ignored by the server on
/// <c>PUT /v1/rules</c> (it assigns both); <c>GetRulesAsync</c>/<c>PutRulesAsync</c>'s result always has them
/// set from the stored rows.</summary>
public sealed record RuleModel(string Id, int Ordinal, string Name, bool Enabled, RuleMatchModel Match, IReadOnlyList<RuleTargetModel> Targets, string Fallback);

/// <summary>Mirrors <c>RuleSetJson</c>: the request/response body of <c>GET</c>/<c>PUT /v1/rules</c>.</summary>
public sealed record RuleSetModel(IReadOnlyList<RuleModel> Rules);

/// <summary>Mirrors <c>EvaluateRuleRefJson</c>.</summary>
public sealed record EvaluateRuleRefModel(string Id, string Name);

/// <summary>Mirrors <c>EvaluateCandidateJson</c>.</summary>
public sealed record EvaluateCandidateModel(PartitionRefModel Partition, long? FreeBytes);

/// <summary>Mirrors <c>EvaluateRejectedJson</c>.</summary>
public sealed record EvaluateRejectedModel(PartitionRefModel Partition, string Reason);

/// <summary>Mirrors <c>EvaluateResponseJson</c>: the response of <c>GET /v1/rules/evaluate</c>.</summary>
public sealed record EvaluateModel(EvaluateRuleRefModel? MatchedRule, IReadOnlyList<EvaluateCandidateModel> Candidates, IReadOnlyList<EvaluateRejectedModel> Rejected);

// ---- Trash (FS §7) ----

/// <summary>Mirrors the server's <c>TrashEntryJson</c>. <c>Holder</c> true means this entry's own trash slot
/// holds the physical object; the other entries sharing its blob are references.</summary>
public sealed record TrashEntryModel(
    string Id,
    string OriginalPath,
    string Name,
    long Size,
    string? Sha256,
    DateTimeOffset TrashedAt,
    string Reason,
    PartitionRefModel? Partition,
    string? BlobId,
    int RefCount,
    bool Holder);

/// <summary>Mirrors the server's <c>PurgeResultJson</c>.</summary>
public sealed record PurgeResultModel(int Purged);

// ---- Rebalance (FS §9) ----

/// <summary>One planned move; <c>From</c>/<c>To</c> are partition ids.</summary>
public sealed record RebalanceMoveModel(string BlobId, string From, string To, long Size);

/// <summary>Mirrors the server's <c>RebalancePlanJson</c> (FS §9). <see cref="Id"/> and
/// <see cref="ExpiresAt"/> are null for a dry run, which the server never stores.</summary>
public sealed record RebalancePlanModel(
    string? Id,
    string Mode,
    IReadOnlyList<RebalanceMoveModel> Moves,
    long EstimatedBytes,
    DateTimeOffset? ExpiresAt,
    string? AppliedJobId);

// ---- Integrity (FS §8.2) ----

/// <summary>Mirrors the server's <c>IntegrityIssueJson</c>. <see cref="Paths"/> holds every reference to the
/// damaged blob; a trashed one is the path it used to have, marked <c>(trash)</c>.</summary>
public sealed record IntegrityIssueModel(
    string BlobId,
    string Sha256,
    long Size,
    PartitionRefModel? Partition,
    string VerifyStatus,
    string? VerifyDetail,
    DateTimeOffset? LastVerifiedAt,
    IReadOnlyList<string> Paths);

// ---- Index snapshots (FS §11) ----

/// <summary>Mirrors the server's <c>IndexSnapshotJson</c>: one copy of the index left on one partition.
/// <see cref="Name"/> is what <c>psps index restore --snapshot</c> takes.</summary>
public sealed record IndexSnapshotModel(
    string Id,
    string Name,
    PartitionRefModel? Partition,
    long Size,
    DateTimeOffset CreatedAt);

// ---- Jobs (FS §16) ----

/// <summary>Mirrors the server's <c>JobProgressJson</c>.</summary>
public sealed record JobProgressModel(long Done, long Total, long BytesDone, long BytesTotal, string? CurrentItem);

/// <summary>Mirrors the server's <c>JobJson</c> (FS §13, §16). <c>Params</c> is whatever JSON the job was
/// enqueued with, kept opaque on this side.</summary>
public sealed record JobModel(
    string Id,
    string Kind,
    string Status,
    JobProgressModel? Progress,
    JsonElement Params,
    JsonElement? Result,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    bool CancelRequested)
{
    /// <summary>True once the job can no longer change state on its own.</summary>
    public bool IsTerminal => Status is "succeeded" or "failed" or "cancelled";
}

// ---- Shares (FS §10) ----

/// <summary>Response of <c>POST /v1/shares</c> — the ONE place the share token is ever returned, inside
/// <see cref="Url"/>. Nothing else in the API, and no other model in this client, ever carries it again.</summary>
public sealed record CreatedShareModel(
    string Id,
    string Url,
    DateTimeOffset ExpiresAt,
    string Path,
    int? MaxDownloads,
    bool HasPassword);

/// <summary>Mirrors the server's <c>ShareJson</c> (<c>GET /v1/shares</c>, <c>DELETE /v1/shares/{id}</c>).
/// Deliberately carries no token and no url — the server never returns them here, and this model does not
/// reconstruct one. <see cref="Path"/> is null when the share is dangling (the node it points at is gone).</summary>
public sealed record ShareModel(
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
    DateTimeOffset? LastAccessAt);

/// <summary>What <c>POST /v1/files/move</c>, <c>POST /v1/files/copy</c> and <c>DELETE /v1/files</c> answer
/// since M6 (FS §3.3). A synchronous operation reports the node it produced (<see cref="Job"/> null); a folder
/// operation over a subtree that holds files reports the job it became, answered <c>202</c>, which the caller
/// follows with <see cref="PspsClient.WaitForJobAsync"/> or <see cref="PspsClient.WatchJobAsync"/>. A delete
/// that finished synchronously has neither: its <c>204</c> carries no body.</summary>
public sealed record NodeOrJobModel(NodeModel? Node, JobModel? Job);
