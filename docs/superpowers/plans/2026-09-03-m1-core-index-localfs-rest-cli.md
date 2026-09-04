# M1 — Namespace core, index, LocalFs adapter, basic REST + CLI

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test` before every commit. Steps use checkbox syntax.

**Goal:** A working single-partition proxy: upload/download/list/stat/move/copy/mkdir/delete over REST with API-key auth, backed by a SQLite index and a LocalFs adapter, driven by the `psps` CLI.

**Architecture:** DS §1–§6, §7.1, §9.1–§9.2, §10.1, §11. Core is pure (domain, abstractions, services). Index = EF Core SQLite implementing Core repository interfaces. LocalFs adapter implements `IStorageAdapter`. Server hosts minimal APIs and wires DI. Client is a hand-written REST client; CLI uses it.

**Tech Stack:** as in `Directory.Packages.props` (already pinned). New packages allowed in this milestone: none beyond what is pinned (add a `PackageVersion` line if a task genuinely needs one and say so in the commit).

**Spec:** `docs/FUNCTIONAL_SPEC.md` (FS) §3, §4.1–4.2, §6.1, §6.3, §6.4, §12, §13, §15, §17, §18; `docs/DESIGN_SPEC.md` (DS) §3, §4, §5, §6.1, §6.4, §7.1, §9.1–9.2, §10.1, §10.3, §11, §12; `docs/IMPLEMENTATION_PLAN.md` M1; ADR-0009, ADR-0010, ADR-0015.

## Global Constraints

- `.NET 10`, C# 14, file-scoped namespaces, `sealed` by default, records for DTOs/value objects, all I/O async with `CancellationToken ct` last, no sync-over-async, warnings are errors, nullable enabled, no `TODO` without an issue reference.
- `Psps.Core` references only `Microsoft.Extensions.Logging.Abstractions` (and the BCL, including `System.Text.Json`). No ASP.NET, EF, provider SDKs.
- Never buffer a whole file. Streams only.
- Files are stored at `<root>/<virtual path without leading slash>`; temporary uploads at `<parent>/.psps-upload-<ulid>-<name>` then moved.
- Ordinal string comparison everywhere for paths/names (`StringComparison.Ordinal`); SQLite `BINARY` collation.
- Serilog structured logging; never interpolate user paths or secrets into templates.
- Interim semantics in M1 (replaced in later milestones; say so in a code comment referencing the milestone, not a TODO): no placement rules/reservations (M2), no resumable uploads/dedup/same-content check (M3), no trash (M6): overwrite and delete remove the old object permanently.
- Commit message format `M1.<step>: <what>` with the trailers used in M0.

## File map (who owns what)

```
src/Psps.Core/
  Ids/Ulid.cs, Ids/Id.cs
  Time/IClock.cs, Time/SystemClock.cs
  Paths/VirtualPath.cs, Paths/ProviderPath.cs, Paths/PathRules.cs
  Errors/PspsException.cs (+ one file per subtype family: NamespaceErrors.cs, TransferErrors.cs, AuthErrors.cs)
  Domain/Partition.cs, Node.cs, Blob.cs, ApiKey.cs, Setting.cs, SchemaMeta.cs, Enums.cs
  Abstractions/Storage/IStorageAdapter.cs, IStorageAdapterFactory.cs, IUploadSession.cs, AdapterCapabilities.cs, StorageRecords.cs, StorageExceptions.cs, PartitionConfig.cs, ConfigSchema.cs, IOAuthFlow.cs
  Abstractions/Index/INodeRepository.cs, IBlobRepository.cs, IPartitionRepository.cs, IApiKeyRepository.cs, ISettingsRepository.cs, ISchemaMetaRepository.cs, IUnitOfWork.cs, Paging.cs
  Abstractions/Security/ISecretProtector.cs
  Security/MasterKey.cs, AesGcmSecretProtector.cs, ApiKeyFormat.cs
  Streams/HashingStream.cs, LengthEnforcingStream.cs
  Adapters/IAdapterRegistry.cs, AdapterRegistry.cs
  Services/NamespaceService.cs, UploadService.cs, DownloadService.cs, PartitionService.cs, ApiKeyService.cs, SimplePlacement.cs
  Options/PspsOptions.cs
src/Psps.Index/
  PspsDbContext.cs, Configurations/*.cs, Migrations/*, Repositories/*.cs, UnitOfWork.cs, IndexServiceCollectionExtensions.cs, IndexInitializer.cs, DesignTimeDbContextFactory.cs
src/Psps.Adapters.LocalFs/
  LocalFsAdapterFactory.cs, LocalFsAdapter.cs, LocalFsConfig.cs, LocalFsUploadSession.cs (M3 completes)
src/Psps.Server/
  PspsServer.cs, Hosting/{RequestIdMiddleware,ApiKeyAuthenticationHandler,ScopePolicies,PspsExceptionHandler,ForbiddenResultHandler,InsecureTransportMiddleware,StartupInitializer,ReadinessState}.cs
  Api/Rest/{Dto,StatusEndpoints,FilesEndpoints,FoldersEndpoints,PartitionsEndpoints,AuthKeysEndpoints,HealthEndpoints,NodeJson}.cs
src/Psps.Client/ PspsClient.cs, PspsApiException.cs, Models.cs
src/Psps.Cli/ Program.cs, Commands/*.cs, Profiles.cs, RemotePath.cs, ExitCodes.cs, Output.cs
tests/Psps.Core.Tests/ Paths/*, Security/*, Streams/*, Ids/*
tests/Psps.Index.Tests/ SqliteFixture.cs, *RepositoryTests.cs
tests/Psps.Adapters.Contract/ StorageAdapterContractTests.cs, LocalFs/LocalFsContractTests.cs, Fakes/ (FaultyAdapter arrives in M2)
tests/Psps.Server.Tests/ PspsFactory.cs, FilesApiTests.cs, AuthTests.cs, PartitionsApiTests.cs, PathValidationTests.cs, Cli/CliRoundTripTests.cs, Perf/LargeTransferTests.cs
```

---

## Shared contracts (every task must match these exactly)

### Ids and clock

```csharp
namespace Psps.Core.Ids;
public static class Ulid { public static string NewString(); }                 // 26-char Crockford base32, monotonic within a ms
public static class Id
{
    public static string New(string prefix) => $"{prefix}_{Ulid.NewString()}";
    public const string Partition = "p", Node = "n", Blob = "b", Upload = "u", Rule = "r", ApiKey = "k", Share = "sh", Job = "j", RebalancePlan = "rp", IndexSnapshot = "is", Reservation = "rv";
}
namespace Psps.Core.Time;
public interface IClock { DateTimeOffset UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }
```

### Paths (DS §3.1, FS §3.1)

```csharp
namespace Psps.Core.Paths;
public readonly record struct VirtualPath
{
    public static VirtualPath Root { get; }
    public static VirtualPath Parse(string path);            // throws InvalidPathException(reason)
    public static bool TryParse(string path, out VirtualPath result, out string? error);
    public string Value { get; }                              // "/" or "/a/b" — NFC, no trailing slash
    public bool IsRoot { get; }  public bool IsVolume { get; }
    public string Name { get; }                               // "" for root
    public string? Volume { get; }                            // first segment or null
    public ImmutableArray<string> Segments { get; }
    public VirtualPath Parent { get; }                        // root.Parent == root
    public int Depth { get; }                                 // root 0, volume 1
    public VirtualPath Append(string name);                   // validates name
    public bool IsAncestorOf(VirtualPath other);              // strict
    public VirtualPath RelativeTo(VirtualPath ancestor);      // returns "/rest" style path? NO: returns ProviderPath — see below
    public ProviderPath ToProviderPath();                     // "a/b" ; root -> ProviderPath.Root ("")
    public override string ToString() => Value;
}
public readonly record struct ProviderPath(string Value)      // "" for root, otherwise "a/b" with '/' separators, no leading/trailing slash
{
    public static ProviderPath Root { get; }
    public static ProviderPath Parse(string value);           // normalises "/a/b/" -> "a/b"; rejects "..", empty segments, NUL
    public bool IsRoot { get; } public string Name { get; } public ProviderPath Parent { get; }
    public ImmutableArray<string> Segments { get; }
    public ProviderPath Combine(string name); public ProviderPath Combine(ProviderPath relative);
    public override string ToString() => Value;
}
public static class PathRules
{
    public const int MaxPathBytes = 1024, MaxNameBytes = 255;
    public static readonly ImmutableHashSet<string> ReservedVolumeNames = ["v1","s","healthz","readyz","metrics","openapi"];
    public static string? ValidateName(string name);          // null if ok else reason: Empty, Dot, Slash, Control, Whitespace, TooLong, Reserved(.psps)
    public static string? ValidateVolumeName(string name);    // bucket rule (ADR-0010) + reserved names + ValidateName
    public static bool IsBucketName(string name);
}
```
`RelativeTo` is dropped from this milestone (nothing needs it). `VirtualPath.Parse` rules, in order: not null/empty; must start with `/`; NFC-normalise; split on `/`; drop a single trailing empty segment (trailing slash) unless root; every segment `ValidateName`; first segment additionally `ValidateVolumeName`; total UTF-8 bytes ≤ 1024. `InvalidPathException.Reason` is one of the reason strings.

### Errors (FS §15 codes)

```csharp
namespace Psps.Core.Errors;
public abstract class PspsException(string code, string message) : Exception(message)
{ public string Code { get; } = code; public IReadOnlyDictionary<string, object?>? Details { get; init; } }
public sealed class InvalidPathException(string reason, string message) : PspsException("InvalidPath", message) { public string Reason { get; } = reason; }
public sealed class NotFoundException(string message) : PspsException("NotFound", message);
public sealed class BlobNotFoundException(string message) : PspsException("BlobNotFound", message);
public sealed class AlreadyExistsException(string message) : PspsException("AlreadyExists", message);
public sealed class ConflictException(string message) : PspsException("Conflict", message);
public sealed class PreconditionFailedException(string message) : PspsException("PreconditionFailed", message);
public sealed class ChecksumMismatchException(string message) : PspsException("ChecksumMismatch", message);
public sealed class LengthRequiredException(string message) : PspsException("LengthRequired", message);
public sealed class InsufficientStorageException(string message) : PspsException("InsufficientStorage", message);
public sealed class PartitionUnavailableException(string partitionName, string message) : PspsException("PartitionUnavailable", message) { public string PartitionName { get; } = partitionName; }
public sealed class PartitionReadOnlyException(string message) : PspsException("PartitionReadOnly", message);
public sealed class RuleValidationException(string message) : PspsException("RuleValidation", message);
public sealed class UnauthorizedException(string message) : PspsException("Unauthorized", message);
public sealed class ForbiddenException(string message) : PspsException("Forbidden", message);
public sealed class JobConflictException(string message) : PspsException("JobConflict", message);
public sealed class ValidationException(string message) : PspsException("Validation", message);   // bad request bodies/params -> 400
```
HTTP mapping (Server task): InvalidPath/Validation/LengthRequired(411)/… → 400 except: NotFound/BlobNotFound 404, AlreadyExists/Conflict/PartitionReadOnly/JobConflict 409, PreconditionFailed 412, ChecksumMismatch 422, LengthRequired 411, InsufficientStorage 507, PartitionUnavailable 503, Unauthorized 401, Forbidden 403, `StorageRateLimitedException`/`StorageUnavailableException` 503 `ProviderError` retryable=true, `StorageNotFoundException` 404, other `StorageException` 502 `ProviderError` retryable=false, anything else 500 `Internal`.

### Domain (DS §3.2) — plain classes used directly as EF entities

```csharp
namespace Psps.Core.Domain;
public enum PartitionState { Active, ReadOnly, Draining, Disabled, Unreachable }   // stored as text "active|readonly|draining|disabled|unreachable"
public enum NodeKind { Folder = 0, File = 1 }
public enum NodeState { Live = 0, Trashed = 1, Missing = 2 }
public enum VerifyStatus { Ok, Missing, SizeMismatch, HashMismatch, Unverifiable }  // text
public sealed class Partition
{
    public required string Id { get; set; } public required string Name { get; set; } public required string Provider { get; set; }
    public string Root { get; set; } = "ps-ps"; public PartitionState State { get; set; } = PartitionState.Active;
    public long? CapacityBytes { get; set; } public long? CapacityOverrideBytes { get; set; }
    public long UsedBytes { get; set; } public long ReservedBytes { get; set; } public long? ProviderUsedBytes { get; set; }
    public long HeadroomBytes { get; set; } = 512L * 1024 * 1024; public double HeadroomPercent { get; set; } = 2;
    public int Priority { get; set; } public List<string> Tags { get; set; } = [];        // JSON array column
    public string ConfigJson { get; set; } = "{}";                                        // secrets encrypted (enc:v1:...)
    public bool HealthOk { get; set; } = true; public DateTimeOffset? HealthCheckedAt { get; set; } public string? HealthError { get; set; }
    public bool AuthFailure { get; set; } public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; } public bool Drained { get; set; }
}
public sealed class Node
{
    public required string Id { get; set; } public string? ParentId { get; set; } public required string Name { get; set; }
    public NodeKind Kind { get; set; } public required string Path { get; set; } public NodeState State { get; set; }
    public long Size { get; set; } public string? ContentType { get; set; }
    public DateTimeOffset Mtime { get; set; } public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; }
    public string? BlobId { get; set; } public bool IsCanonical { get; set; } public string? UserMetaJson { get; set; }
    public DateTimeOffset? TrashedAt { get; set; } public string? TrashOriginalPath { get; set; } public string? TrashReason { get; set; } public string? TrashProviderRef { get; set; }
}
public sealed class Blob
{
    public required string Id { get; set; } public required string Sha256 { get; set; } public required string Md5 { get; set; }
    public long Size { get; set; } public required string ETag { get; set; } public string? ProviderHashKind { get; set; } public string? ProviderHash { get; set; }
    public required string PartitionId { get; set; } public required string ProviderRef { get; set; } public required string HolderNodeId { get; set; }
    public int RefCount { get; set; } = 1; public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastVerifiedAt { get; set; } public VerifyStatus VerifyStatus { get; set; } = VerifyStatus.Ok; public string? VerifyDetail { get; set; }
}
public enum ApiScope { Ro = 0, Rw = 1, Admin = 2 }   // text "ro|rw|admin"; Admin ⊇ Rw ⊇ Ro
public sealed class ApiKey
{
    public required string Id { get; set; } public required string Name { get; set; } public required string Prefix { get; set; }
    public required string Hash { get; set; } public ApiScope Scope { get; set; }
    public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset? LastUsedAt { get; set; } public DateTimeOffset? RevokedAt { get; set; }
}
public sealed class Setting { public required string Key { get; set; } public required string ValueJson { get; set; } public DateTimeOffset UpdatedAt { get; set; } }
public sealed class SchemaMeta { public required string Key { get; set; } public required string Value { get; set; } }
public static class SchemaMetaKeys { public const string IndexFormatVersion = "index_format_version", MasterKeyFingerprint = "master_key_fingerprint", InstanceId = "instance_id"; }
```
Timestamps: EF value converter `DateTimeOffset` ⇄ unix-ms `INTEGER`. Enums ⇄ lowercase text (PartitionState "readonly"), except `NodeKind`/`NodeState` stored as `INTEGER` per DS. Table names snake_case plural (`partitions`, `nodes`, `blobs`, `api_keys`, `settings`, `schema_meta`), column names snake_case.

### Repositories (Core interfaces; Index implements)

```csharp
namespace Psps.Core.Abstractions.Index;
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
public interface INodeRepository
{
    Task<Node?> GetByIdAsync(string id, CancellationToken ct);
    Task<Node?> GetLiveByPathAsync(VirtualPath path, CancellationToken ct);
    Task<IReadOnlyList<Node>> GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct);
    Task<Page<Node>> ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct);      // live only, ORDER BY name (BINARY); parentId null = volumes
    Task<Page<Node>> ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct);     // live only, path-ordered, excludes root itself
    Task<int> CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);
    Task<bool> HasLiveChildrenAsync(string nodeId, CancellationToken ct);
    Task AddAsync(Node node, CancellationToken ct);
    Task UpdateAsync(Node node, CancellationToken ct);
    Task DeleteAsync(string id, CancellationToken ct);
    Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct);           // DS §3.3 UPDATE ... substr
    IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);              // path order, batched internally
}
public interface IBlobRepository
{
    Task<Blob?> GetByIdAsync(string id, CancellationToken ct);
    Task AddAsync(Blob blob, CancellationToken ct); Task UpdateAsync(Blob blob, CancellationToken ct); Task DeleteAsync(string id, CancellationToken ct);
    Task<Blob?> FindLiveAsync(string sha256, long size, CancellationToken ct);          // M3 uses; implement now: joins live canonical node on active|readonly partition
}
public interface IPartitionRepository
{
    Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct);
    Task<Partition?> GetByIdAsync(string id, CancellationToken ct);
    Task<Partition?> GetByNameAsync(string name, CancellationToken ct);
    Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct);
    Task AddAsync(Partition p, CancellationToken ct); Task UpdateAsync(Partition p, CancellationToken ct); Task DeleteAsync(string id, CancellationToken ct);
    Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct);            // single UPDATE
    Task<int> CountBlobsAsync(string partitionId, CancellationToken ct);
}
public interface IApiKeyRepository
{
    Task<ApiKey?> GetByPrefixAsync(string prefix, CancellationToken ct);
    Task<ApiKey?> GetByIdAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<ApiKey>> GetAllAsync(CancellationToken ct);
    Task AddAsync(ApiKey key, CancellationToken ct); Task UpdateAsync(ApiKey key, CancellationToken ct);
}
public interface ISettingsRepository { Task<string?> GetAsync(string key, CancellationToken ct); Task SetAsync(string key, string valueJson, CancellationToken ct); Task<IReadOnlyDictionary<string,string>> GetAllAsync(CancellationToken ct); }
public interface ISchemaMetaRepository { Task<string?> GetAsync(string key, CancellationToken ct); Task SetAsync(string key, string value, CancellationToken ct); }
public interface IUnitOfWork
{
    /// Runs work inside one transaction (BEGIN IMMEDIATE). Repository writes inside are committed together; a throw rolls back. Nested calls join the outer transaction.
    Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);
    Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken ct);
}
```
Rule: **every repository write method persists immediately** (`SaveChangesAsync`); transactions only group them. Never hold a transaction across an adapter call.

### Storage abstractions (DS §5) — verbatim, plus the pieces DS leaves implicit

```csharp
namespace Psps.Core.Abstractions.Storage;
public sealed record PartitionConfig(string PartitionId, string Name, string Root, JsonObject Config);   // Config already decrypted
public sealed record ConfigField(string Name, string Type, bool Required, bool Secret, string? Description = null);  // Type: "string"|"integer"|"boolean"
public sealed record ConfigSchema(IReadOnlyList<ConfigField> Fields)
{
    public IEnumerable<string> SecretFieldNames => Fields.Where(f => f.Secret).Select(f => f.Name);
    public IReadOnlyList<string> Validate(JsonObject config);     // list of problems; empty = ok (unknown fields are problems, wrong types, missing required)
    public JsonObject ToJsonSchema();                              // {"type":"object","properties":{...,"x-secret":true},"required":[...],"additionalProperties":false}
}
public interface IOAuthFlow { }   // placeholder shape for M7; keep empty interface now
public interface IStorageAdapterFactory { string ProviderKind { get; } ConfigSchema ConfigSchema { get; } IOAuthFlow? OAuth { get; } Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct); }
public interface IStorageAdapter : IAsyncDisposable
{
    AdapterCapabilities Capabilities { get; }
    Task<HealthResult> CheckHealthAsync(CancellationToken ct);
    Task<QuotaInfo> GetQuotaAsync(CancellationToken ct);
    Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct);
    IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct);
    Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct);
    Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct);
    Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct);
    Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct);
    Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);
    Task<ProviderRef> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);
    Task DeleteAsync(ProviderRef @ref, CancellationToken ct);
    Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct);
    Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct);
}
public interface IUploadSession : IAsyncDisposable
{
    long BytesAccepted { get; } int NextPartNumber { get; } bool SupportsUnorderedParts { get; }
    Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct);
    Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct);
    Task AbortAsync(CancellationToken ct);
    string Serialize();
}
[Flags] public enum AdapterCapabilities { None = 0, UnorderedParts = 1, ServerSideMove = 2, ServerSideCopy = 4, ReportsQuota = 8, RangeRead = 16, ProviderMd5 = 32, ProviderSha256 = 64, ProviderQuickXor = 128, ProviderDropboxHash = 256, PreservesMtime = 512, CaseSensitive = 1024 }
public sealed record ObjectInfo(ProviderPath Path, ProviderRef Ref, bool IsFolder, long Size, DateTimeOffset? Modified, string? Md5, string? Sha256, string? ProviderHash, string? ETag);
public sealed record PutResult(ProviderRef Ref, long Size, string? Md5, string? Sha256, string? ProviderHash, string? ETag);
public sealed record PartResult(int PartNumber, long Size, string? ETag);
public sealed record QuotaInfo(long? CapacityBytes, long? UsedBytes);
public sealed record HealthResult(bool Ok, string? Error, QuotaInfo? Quota);
public sealed record ProviderRef(string Json);
public readonly record struct ByteRange(long Start, long? End);              // inclusive End; End null = to end of object
public sealed record PutOptions(string? ContentType = null, DateTimeOffset? Mtime = null, IReadOnlyDictionary<string,string>? UserMeta = null, string? ExpectedSha256 = null);
public sealed record CompleteOptions(IReadOnlyList<PartResult>? Parts = null);
public class StorageException(string provider, string message, int? providerStatus = null, string? providerMessage = null, Exception? inner = null) : Exception(message, inner)
{ public string Provider { get; } = provider; public int? ProviderStatus { get; } = providerStatus; public string? ProviderMessage { get; } = providerMessage; }
public sealed class StorageNotFoundException(...) : StorageException(...); // same ctor shape for: StorageConflictException, StorageQuotaExceededException, StorageAuthException, StorageRateLimitedException, StorageUnavailableException, StorageNotSupportedException
```

### Security (DS §9.1–9.2)

```csharp
namespace Psps.Core.Abstractions.Security;
public interface ISecretProtector { string Protect(string plaintext); string Unprotect(string protectedValue); bool IsProtected(string value); }   // "enc:v1:<base64(nonce||ct||tag)>"
namespace Psps.Core.Security;
public sealed class MasterKey(byte[] key) { public ReadOnlyMemory<byte> Key { get; } public string Fingerprint { get; }  /* SHA-256(key) first 16 hex chars */
    public static MasterKey FromEnvironmentValue(string value);  /* hex (64 chars) or base64 (44 chars) -> 32 bytes, else throws */
    public static MasterKey Generate(); public static MasterKey LoadOrCreate(string dataDir, string? envValue);   /* file "master.key" holds 64 hex chars; chmod 600 on Unix */ }
public sealed class AesGcmSecretProtector(MasterKey key) : ISecretProtector;
public static class ApiKeyFormat
{   // "psps_<8 char prefix>_<43 char base64url of 32 random bytes>"
    public static (string Token, string Prefix, string Hash) Create();          // Hash = SHA-256 hex of the full token
    public static bool TryParse(string token, out string prefix);                // validates shape only
    public static string HashOf(string token);
}
```

### Streams and services (DS §6.1, §6.4, §8.2)

```csharp
namespace Psps.Core.Streams;
public sealed class HashingStream(Stream inner) : Stream   // read-through; after EOF: Sha256Hex, Md5Hex (lowercase), BytesRead
public sealed class LengthEnforcingStream(Stream inner, long expectedLength) : Stream   // throws LengthMismatchException(expected, actual) at EOF if short, or when more bytes than expected are read
public sealed class LengthMismatchException(long expected, long actual) : IOException

namespace Psps.Core.Adapters;
public interface IAdapterRegistry
{
    IReadOnlyDictionary<string, IStorageAdapterFactory> Factories { get; }
    Task<IStorageAdapter> GetAsync(Partition partition, CancellationToken ct);   // cached per partition id; config decrypted via ISecretProtector
    Task InvalidateAsync(string partitionId);                                     // disposes cached instance
}

namespace Psps.Core.Services;
public sealed record ListOptions(bool Recursive = false, string? Cursor = null, int Limit = 1000);   // Limit clamped to 1..5000
public sealed record NodeInfo(Node Node, Blob? Blob, Partition? Partition);                       // what the API renders
public sealed class NamespaceService(INodeRepository nodes, IBlobRepository blobs, IPartitionRepository partitions, IAdapterRegistry adapters, IUnitOfWork uow, IClock clock, ILogger<NamespaceService> log)
{
    Task<NodeInfo> StatAsync(VirtualPath path, CancellationToken ct);                                      // NotFound
    Task<Page<NodeInfo>> ListAsync(VirtualPath path, ListOptions options, CancellationToken ct);            // path must be a live folder (root ok)
    Task<Node> EnsureFolderAsync(VirtualPath path, CancellationToken ct);                                   // mkdir -p in index; idempotent; file in the way -> Conflict; root -> InvalidPath
    Task<NodeInfo> MoveAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct);       // file: tx(index) + adapter move + compensate; folder: M1 synchronous per-file moves (M6 -> job)
    Task<NodeInfo> CopyAsync(VirtualPath from, VirtualPath to, bool overwrite, CancellationToken ct);       // file only in M1: adapter CopyAsync (or stream) -> new blob; folder -> ValidationException("folder copy arrives in M6")
    Task DeleteAsync(VirtualPath path, bool recursive, CancellationToken ct);                              // M1: permanent; folder needs recursive when non-empty; deletes objects then rows
}
public sealed record PutRequest(VirtualPath Path, Stream Content, long Length, string? ContentType, DateTimeOffset? Mtime, string? ExpectedSha256, string? PartitionOverride, bool FailIfExists /* If-None-Match: * */);
public sealed record PutOutcome(NodeInfo Node, bool Created);      // Created=false => overwrite (200)
public sealed class UploadService(...) { Task<PutOutcome> PutAsync(PutRequest request, CancellationToken ct); }
public sealed record DownloadResult(NodeInfo Node, Stream Content, long Start, long Length, long TotalSize, bool IsPartial) : IAsyncDisposable;
public sealed class DownloadService(...) { Task<DownloadResult> OpenAsync(VirtualPath path, ByteRange? range, CancellationToken ct); }   // range beyond size -> RangeNotSatisfiableException (416) — add to Errors (code "RangeNotSatisfiable")
public sealed record PartitionCreate(string Name, string Provider, string? Root, JsonObject Config, IReadOnlyList<string>? Tags, int? Priority);
public sealed class PartitionService(...)
{
    Task<IReadOnlyList<Partition>> ListAsync(CancellationToken ct); Task<Partition> GetAsync(string idOrName, CancellationToken ct);
    Task<Partition> AddAsync(PartitionCreate create, CancellationToken ct);   // validate name unique + schema; encrypt secrets; create adapter; CheckHealth; EnsureFolder(root); read quota; persist
    Task RemoveAsync(string idOrName, bool force, CancellationToken ct);      // refuse when blobs exist unless force (force: blobs/nodes stay, nodes are marked Missing)
    JsonObject Redact(Partition p);                                            // config with secret fields replaced by "***"
}
public sealed record CreatedApiKey(ApiKey Key, string Token);
public sealed class ApiKeyService(...) { Task<CreatedApiKey> CreateAsync(string name, ApiScope scope, CancellationToken ct); Task<IReadOnlyList<ApiKey>> ListAsync(ct); Task RevokeAsync(string id, ct); Task<ApiKey?> AuthenticateAsync(string token, ct); /* prefix lookup + FixedTimeEquals; touches LastUsedAt at most once per minute */ }
public sealed class SimplePlacement(IPartitionRepository partitions)   // M1 only; M2 replaces with PlacementEngine
{ Task<Partition> ChooseAsync(long size, string? overrideIdOrName, CancellationToken ct); }   // override: must exist & be Active (ReadOnly -> PartitionReadOnly); else Active partition with most free (capacity-used-headroom), InsufficientStorage if none fits
```

`UploadService.PutAsync` sequence in M1: validate (`Path` must not be root or volume-level file: files need Depth ≥ 2) → `EnsureFolderAsync(parent)` → existing live node at path? if `FailIfExists` → PreconditionFailed; if existing is a folder → Conflict → `SimplePlacement.ChooseAsync` → adapter → `EnsureFolderAsync(parent provider path)` → `PutAsync` to temp name `<parent>/.psps-upload-<ulid>-<name>` through `LengthEnforcingStream` + `HashingStream` (with `PutOptions`) → verify `ExpectedSha256` (mismatch: delete temp, throw ChecksumMismatch) → if overwriting: delete old object via adapter (M1 interim) → `MoveAsync(temp → final)` → tx: create `Blob` (ETag = `"<md5 hex>"` quoted, HolderNodeId = node id, RefCount 1) + create/update `Node` (IsCanonical true, Size, ContentType default `application/octet-stream`, Mtime = request or now) + `AdjustUsedBytesAsync(+size)` (and −old size when overwriting; delete old blob row) → return. Body length mismatch → `LengthMismatchException` → delete temp → `ValidationException("body shorter than Content-Length")` (400).

`PspsOptions` (bound from configuration; camelCase section names as in FS §18): `DataDir` (default `/data`), `Server { Listen="http://0.0.0.0:8080", AllowInsecure=false, PublicUrl?, TrustedProxies=[] }`, `Upload { PartSize=32 MiB, SingleShotMaxBytes=256 MiB, PartBufferBytes=1 GiB, SessionTtl="24:00:00" }`, `Placement { DefaultHeadroomPercent=2, DefaultHeadroomBytes=512 MiB }`, `Dedup { Mode="reference" }`, `Trash { Retention="30.00:00:00" }`, `Health { Interval="00:05:00" }`. Add the remaining FS §18 keys with defaults now (Integrity, Jobs, Index, Share, Providers, S3) so later milestones only read them.

### REST shapes (Server task; Client mirrors)

Node JSON exactly FS §13. Error envelope exactly FS §15 (`requestId` = `X-Request-Id`). List response: `{ "items": [Node...], "nextCursor": "..."|null }`. Partition JSON: `{ id, name, provider, root, state, capacityBytes, usedBytes, reservedBytes, providerUsedBytes, headroomBytes, headroomPercent, priority, tags, config (redacted), health: { ok, checkedAt, error, authFailure }, drained, createdAt, updatedAt }`. Key JSON: `{ id, name, prefix, scope, createdAt, lastUsedAt, revokedAt }`; create returns additionally `token`. Status JSON: `{ version, totals: { capacityBytes, usedBytes, freeBytes, partitions }, partitions: [ { id, name, provider, state, capacityBytes, usedBytes, freeBytes, health } ] }`.

Upload response headers: `ETag`, `X-Psps-Partition: <name>`, `X-Psps-Sha256`. Download headers per FS §6.3 (`Content-Length`, `Content-Type`, `ETag`, `Last-Modified`, `Accept-Ranges: bytes`, `X-Psps-Sha256`, `X-Psps-Partition`, `Content-Range` on 206). Conditionals: `If-None-Match` (ETag match → 304), `If-Modified-Since` → 304. Single `Range: bytes=a-b|a-|-n`; syntactically valid but unsatisfiable → 416 with `Content-Range: bytes */size`; malformed or multi-range headers are ignored (200 full body). `PUT` without `Content-Length` (chunked) → 411 `LengthRequired`.

Auth: scheme `ApiKey` via a custom `AuthenticationHandler`; claims: `sub` = key id, `scope` = ro|rw|admin, `name`. Policies `ro` (any scope), `rw` (rw|admin), `admin`. 401/403 bodies use the error envelope. `/healthz`, `/readyz`, `/openapi/v1.json` anonymous.

### CLI shapes

Global options: `--server` (env `PSPS_SERVER`), `--key` (env `PSPS_API_KEY`), `--profile`, `--json`. Profiles file `~/.config/psps/profiles.toml` (Windows: `%APPDATA%/psps/profiles.toml`) — minimal TOML subset written/read by `Profiles.cs`: `current = "name"` at top, `[profiles.<name>]` tables with `server = "..."`, `key = "..."`. Remote paths `ps:/photos/x`; local otherwise. Exit codes: 0 ok, 1 generic, 2 usage, 3 not found, 4 conflict, 5 insufficient storage, 6 auth, 7 provider error (map from `PspsApiException.Code`). The CLI is testable in-process: `Psps.Cli.Program.RunAsync(string[] args, CliEnvironment env)` where `CliEnvironment { TextWriter Out, TextWriter Err, Func<string /*server*/, string /*key*/, HttpClient> HttpClientFactory, string ProfilesPath }`; `Main` builds the default environment.

---

## Task 1: Core foundations — ids, clock, paths, errors, domain, abstractions, security, streams

**Files:** create everything under `src/Psps.Core/` listed in the file map except `Adapters/*`, `Services/*`, `Options/*`; tests `tests/Psps.Core.Tests/{Ids/UlidTests.cs, Paths/VirtualPathTests.cs, Paths/ProviderPathTests.cs, Security/SecretProtectorTests.cs, Security/ApiKeyFormatTests.cs, Streams/HashingStreamTests.cs, Streams/LengthEnforcingStreamTests.cs, Abstractions/ConfigSchemaTests.cs}`. Delete `ScaffoldTests.cs` from `Psps.Core.Tests` once real tests exist.

**Interfaces:** Produces every type in "Shared contracts" above except services/registry/options.

- [ ] Write failing tests first for each unit (theory data): VirtualPath (root; `/photos`; NFC: `"/photos/é"` parses to precomposed; trailing slash stripped; `//`, `/a/../b`, `/a/./b`, `/a/ b`, `/a/b /`, control char, `>1024` bytes, name `>255` bytes, `.psps-trash` anywhere, volumes `v1`, `Photos` (uppercase), `ab`, 64 chars, `192.168.0.1`, `a..b`, `-abc`; `Append`, `Parent`, `IsAncestorOf`, `ToProviderPath`). ProviderPath normalisation. Ulid: 26 chars, sortable, monotonic in a tight loop. Secret protector round trip, tamper detection, `IsProtected`, fingerprint stable. ApiKeyFormat shape/hash. HashingStream vs `SHA256.HashData`/`MD5.HashData` on random data across odd read sizes. LengthEnforcingStream short/long bodies. ConfigSchema validate + JSON schema output includes `x-secret`.
- [ ] Run `dotnet test tests/Psps.Core.Tests` → fails (types missing).
- [ ] Implement. Notes: `Ulid` uses `RandomNumberGenerator` for 80 random bits, Crockford alphabet `0123456789ABCDEFGHJKMNPQRSTVWXYZ`, lock-free monotonic via `Interlocked` on a (timestamp, random) pair. `MasterKey.LoadOrCreate` writes `master.key` as 64 lowercase hex chars + `\n`, `File.SetUnixFileMode` when not Windows. Bucket-name rule: `^[a-z0-9](?:[a-z0-9.-]{1,61}[a-z0-9])$`, no `..`, not IPv4 dotted quad.
- [ ] `dotnet build -warnaserror && dotnet test` green.
- [ ] Commit `M1.1: core foundations — paths, ids, errors, domain, storage abstractions, secrets, streams`.

## Task 2: Index — EF Core SQLite, migration, repositories, unit of work

**Files:** `src/Psps.Index/*` per file map; `tests/Psps.Index.Tests/{SqliteFixture.cs, NodeRepositoryTests.cs, BlobRepositoryTests.cs, PartitionRepositoryTests.cs, ApiKeyRepositoryTests.cs, SettingsRepositoryTests.cs, UnitOfWorkTests.cs}` (remove `ScaffoldTests.cs`).

**Interfaces:** Consumes Task 1 domain + repository interfaces. Produces `IServiceCollection AddPspsIndex(this IServiceCollection, string dataDir)` registering scoped `PspsDbContext`, all repositories, `IUnitOfWork`; `IndexInitializer.MigrateAsync(IServiceProvider, ct)` applying migrations and setting `schema_meta.index_format_version = "1"`; `IndexInitializer.OpenConnectionAsync` pragmas.

- [ ] Tests first against a temp `psps.db` per test class (fixture deletes the directory): add/get/list children with cursor paging (BINARY order: `B` before `a`), subtree list excludes root, rewrite subtree paths, unique live path constraint raises `AlreadyExistsException` (map `SqliteException` 19 UNIQUE), `AdjustUsedBytesAsync`, `FindLiveAsync` filters partition state, `RunInTransactionAsync` rollback on throw and nested join, pragmas (`journal_mode` = wal, `foreign_keys` = 1) readable via `PRAGMA`.
- [ ] Implement `PspsDbContext` with fluent configurations (snake_case names, converters, indexes from DS §3.2: unique `(parent_id, name)` filtered `state = 0`, unique `(path)` filtered `state = 0`, `(state, trashed_at)`, `(blob_id)`, blobs `(sha256, size)`, `(partition_id)`, `(verify_status)`, api_keys `(prefix)`). Connection string `Data Source=<dataDir>/psps.db;Cache=Shared;Pooling=true`; pragmas applied in a `DbConnectionInterceptor` on `ConnectionOpened`. Cursor = base64url(name or path). `DesignTimeDbContextFactory` uses `PSPS_DATADIR` or `./.data`.
- [ ] Create the migration: `dotnet ef migrations add InitialCreate --project src/Psps.Index --startup-project src/Psps.Index` (install `dotnet-ef` as a local tool: `dotnet new tool-manifest && dotnet tool install dotnet-ef --version 10.0.11`; commit `.config/dotnet-tools.json`). Check the generated SQL creates the filtered unique indexes.
- [ ] Gate green. Commit `M1.2: index — EF Core SQLite context, InitialCreate migration, repositories, unit of work`.

## Task 3: LocalFs adapter and the adapter contract suite

**Files:** `src/Psps.Adapters.LocalFs/*`; `tests/Psps.Adapters.Contract/{StorageAdapterContractTests.cs, AdapterFixture.cs, LocalFs/LocalFsContractTests.cs}` (remove `ScaffoldTests.cs`).

**Interfaces:** Consumes Task 1 storage abstractions. Produces `LocalFsAdapterFactory : IStorageAdapterFactory` (`ProviderKind = "localfs"`, schema fields `path` (string, required), `capacityBytes` (integer, optional)); `abstract class StorageAdapterContractTests { protected abstract Task<IStorageAdapter> CreateAdapterAsync(); protected abstract Task<byte[]?> ReadRawAsync(ProviderPath) /* used to prove mirror layout */ }` with the tests below; `LocalFsContractTests : StorageAdapterContractTests` using a temp dir.

- [ ] Write the contract tests (each `[Fact]`, run against a fresh adapter): put/stat returns size+md5; put creates parent folders; put same path twice overwrites; stat missing → null; list non-recursive returns folders and files sorted by name, recursive returns all files with full provider paths; unicode names (NFC `é`, CJK, emoji) round-trip; `OpenReadAsync` full and ranged (`0-9`, `10-`, `-5` semantic: `ByteRange(Start, End)` inclusive; adapters do not support suffix ranges — Core converts); move renames and old path is gone; copy keeps source; delete idempotent (second delete no throw; missing → success); `DeleteAsync` then stat null; `EnsureFolderAsync` idempotent and safe under 16 concurrent calls; `DeleteFolderIfEmptyAsync` removes empty, leaves non-empty; `OpenReadAsync` on a missing ref throws `StorageNotFoundException`; `MoveAsync` onto an existing object overwrites; capabilities include `RangeRead`; `GetQuotaAsync` returns capacity when configured; provider layout: after `PutAsync("a/b.txt")` the raw file exists at `<root>/ps-ps/a/b.txt` (via `ReadRawAsync`); `BeginUploadAsync`/`ResumeUploadAsync` are exercised in M3 — leave a single test asserting `BeginUploadAsync` returns a session with `NextPartNumber == 1` and `AbortAsync` removes the temporary file.
- [ ] Implement `LocalFsAdapter`: root = `Path.Combine(config.path, root)` where `root` comes from `PartitionConfig.Root` (default `ps-ps`); map `ProviderPath` → OS path with `Path.Combine(root, segments…)`; refuse any segment `..`; `ProviderRef` JSON `{"path":"a/b.txt"}`; `PutAsync` writes to the given path directly (Core already chose a temp name) with `FileStream` async, `FileOptions.Asynchronous | SequentialScan`, 80 KiB buffer; sets `LastWriteTimeUtc` from `PutOptions.Mtime`; computes MD5 while writing (so `PutResult.Md5` is set; `Sha256` null); `MoveAsync` = `File.Move(overwrite: true)` (create parent dirs); `CopyAsync` = `File.Copy`; `DeleteAsync` swallows `FileNotFoundException`/`DirectoryNotFoundException`; `ListAsync` uses `EnumerateFileSystemEntries` (ordinal sorted) and skips nothing (Core filters `.psps-*`); quota: `capacityBytes` if set else `DriveInfo(root).AvailableFreeSpace + used` where used = sum of file sizes under root (walk); `CheckHealthAsync` = root dir exists/creatable; capabilities `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | PreservesMtime` plus `CaseSensitive` if probing (create `.psps-case-probe-<ulid>` file, test `File.Exists` with different case, delete) says so. Map `UnauthorizedAccessException` → `StorageAuthException`, `IOException` with disk full HResult (`0x80070070`, `0x80070027`, errno 28) → `StorageQuotaExceededException`, other `IOException` → `StorageException`. `LocalFsUploadSession` for M1: file opened for append on the given path; `WritePartAsync` appends sequentially; `Serialize` = `{"path":..., "bytes":...}`; `CompleteAsync` returns `PutResult` with MD5 computed by reading the file once (M3 replaces with incremental state); `AbortAsync` deletes the file.
- [ ] Gate green. Commit `M1.3: LocalFs adapter + adapter contract suite`.

## Task 4: Core services — registry, namespace, upload, download, partitions, api keys, options

**Files:** `src/Psps.Core/{Adapters/*, Services/*, Options/PspsOptions.cs}`; tests `tests/Psps.Core.Tests/Services/*` using **in-memory fakes** of the repository interfaces (`Fakes/InMemoryIndex.cs`: simple dictionaries implementing all six repository interfaces + `IUnitOfWork` with no real transactions) and a `Fakes/InMemoryAdapter.cs` implementing `IStorageAdapter` over a `Dictionary<string, byte[]>` (also used by later milestones). Keep fakes in `Psps.Core.Tests/Fakes` and mark `public` so `Psps.Server.Tests` could reuse them via `InternalsVisibleTo`-free project reference if needed later.

**Interfaces:** Consumes Tasks 1–3. Produces services exactly as in "Shared contracts".

- [ ] Tests first: `EnsureFolderAsync` creates chain and is idempotent, refuses root, conflicts with a file; `ListAsync` paging + recursive; `MoveAsync` file rewrites path and calls adapter move, compensates index when adapter throws; folder move rewrites subtree and moves every file; `DeleteAsync` file removes object/blob/node and adjusts `UsedBytes`; folder delete needs `recursive`; `UploadService.PutAsync` happy path writes to temp then final (assert adapter saw `.psps-upload-` then a move), hashes match, node/blob rows, `UsedBytes`; `FailIfExists` → PreconditionFailed; overwrite → old object deleted, `UsedBytes` adjusted, `Created=false`; sha mismatch → temp deleted, nothing recorded; short body → temp deleted; override to `ReadOnly` partition → PartitionReadOnly; no partition fits → InsufficientStorage with `Details["rejected"]`; `DownloadService` full/range/416; `PartitionService.AddAsync` validates schema, encrypts secret fields (fake factory with a secret field), calls `CheckHealthAsync` + `EnsureFolderAsync(root)`, `RemoveAsync` refuses with blobs unless force; `ApiKeyService.AuthenticateAsync` accepts/rejects, revoked keys rejected, `LastUsedAt` throttled via `IClock`.
- [ ] Implement. `AdapterRegistry` holds `ConcurrentDictionary<string, Lazy<Task<IStorageAdapter>>>` keyed by partition id + `UpdatedAt` ticks (so a config change yields a fresh adapter). Decrypt: for each `ConfigSchema.SecretFieldNames` present in `ConfigJson`, `Unprotect`. `NamespaceService.DeleteAsync` on a folder streams files with `StreamLiveFilesUnderAsync`, deletes each object then row, finally folder rows deepest-first, then `DeleteFolderIfEmptyAsync` per partition for each folder (best effort, log on failure). Everything ordinal.
- [ ] Gate green. Commit `M1.4: core services — namespace, upload, download, partitions, api keys, adapter registry`.

## Task 5: Server — host, auth, errors, endpoints, OpenAPI, startup

**Files:** `src/Psps.Server/*` per file map (replace the M0 stub `PspsServer.cs`).

**Interfaces:** Consumes Tasks 1–4. Produces `PspsServer.RunAsync(string[] args, CancellationToken)`, `PspsServer.CreateBuilder(string[] args)` / `PspsServer.Build(WebApplicationBuilder)` → `WebApplication` (used by tests through `WebApplicationFactory<Psps.Server.PspsServer>`? No: `WebApplicationFactory<TEntryPoint>` needs an entry point assembly. Provide `public sealed class ServerEntryPoint` with `public static void Main(string[] args)`? Keep it simple: expose `public static WebApplication BuildApp(string[] args, Action<WebApplicationBuilder>? configure = null)` and let `PspsFactory` (Task 6) start it directly with `TestServer` via `builder.WebHost.UseTestServer()` inside `configure`).

- [ ] Wire: configuration = command line (`--dataDir`, `--urls`), env `PSPS_` prefix (`__` separator), `appsettings.json` from `DataDir`; `PspsOptions` bound from root; Serilog (JSON to console; request logging with method, path, status, elapsed, request id, key prefix); Kestrel `AllowSynchronousIO=false`, `Limits.MaxRequestBodySize=null`, `MinRequestBodyDataRate` relaxed (`new MinDataRate(240, TimeSpan.FromSeconds(30))`); `AddPspsIndex(dataDir)`; `MasterKey.LoadOrCreate(dataDir, env PSPS_MASTER_KEY)` singleton + `AesGcmSecretProtector`; `AdapterRegistry` singleton with the `LocalFsAdapterFactory` (only localfs registered in M1); services scoped; `StartupInitializer : IHostedService` = migrate → read/set `schema_meta.master_key_fingerprint` (mismatch → throw, host fails to start) → set `instance_id` once → `PSPS_BOOTSTRAP_ADMIN_KEY` (if set and no keys exist: create an admin key whose token IS that value: validate shape with `ApiKeyFormat.TryParse`, store its hash) → `ReadinessState.Ready = true`.
- [ ] Middleware order: request id (`X-Request-Id` in → reuse, else ULID; always echoed; pushed into Serilog `LogContext`) → insecure-transport check (reject non-loopback plain HTTP when `!AllowInsecure` and remote not in `TrustedProxies` and no `X-Forwarded-Proto: https` from a trusted proxy → 403 `Forbidden` "plain HTTP not allowed") → exception handler → authentication → authorization → endpoints.
- [ ] Endpoints (route groups with `.RequireAuthorization("ro"|"rw"|"admin")`): `GET /healthz` → `{status:"ok"}`; `GET /readyz` → 200 when ready else 503; `GET /v1/status`; `GET /v1/files`; `GET /v1/files/stat`; `GET|HEAD /v1/files/content` (stream with `CopyToAsync(80 KiB, RequestAborted)`; if the adapter stream ends early → abort the response (`HttpContext.Abort()`) and log; conditionals; ranges); `PUT /v1/files/content` (411 when `Content-Length` missing; headers `Content-Type`, `X-Psps-Sha256`, `X-Psps-Mtime` (RFC 3339), `X-Psps-Partition`, `If-None-Match`; 201/200 + node JSON + `ETag` + `X-Psps-Partition` + `X-Psps-Sha256`); `POST /v1/files/move`, `POST /v1/files/copy` (`{from,to,overwrite?}` → 200 node); `POST /v1/folders` (`{path}` → 201 node, 200 if it already existed); `DELETE /v1/files?path&recursive&permanent` (M1: always permanent; `permanent=true` requires admin; returns 204); `GET /v1/partitions`, `GET /v1/partitions/{id}`, `POST /v1/partitions` (201), `DELETE /v1/partitions/{id}?force` (204) — provider must be `localfs` in M1 else 400 `Validation`; `GET /v1/auth/keys`, `POST /v1/auth/keys` (`{name, scope}` → 201 with `token`), `DELETE /v1/auth/keys/{id}` (204). JSON options: camelCase, `JsonStringEnumConverter` lowercase, ignore nulls off (FS shows nulls). OpenAPI via `AddOpenApi()` + `MapOpenApi("/openapi/v1.json")`.
- [ ] `PspsExceptionHandler : IExceptionHandler` maps per the table in "Errors"; unknown exceptions → 500 `Internal` and `LogError` with request id. `ForbiddenResultHandler : IAuthorizationMiddlewareResultHandler` writes the envelope for 401/403.
- [ ] Manual smoke: `dotnet run --project src/Psps.Cli -- serve --data-dir ./.data --listen http://127.0.0.1:8080` starts, `curl localhost:8080/healthz` and `/readyz` → 200. (Delete `./.data` afterwards; it is git-ignored.)
- [ ] Gate green (no new tests in this task beyond compile; Task 6 tests it). Commit `M1.5: server — host wiring, api-key auth, error envelope, REST endpoints, OpenAPI`.

## Task 6: Integration tests — factory, files, auth, partitions, path validation

**Files:** `tests/Psps.Server.Tests/{PspsFactory.cs, FilesApiTests.cs, AuthTests.cs, PartitionsApiTests.cs, PathValidationTests.cs, StatusTests.cs}` (remove `ScaffoldTests.cs`).

**Interfaces:** Produces `PspsFactory : IAsyncDisposable` — creates a temp data dir, sets `PSPS_BOOTSTRAP_ADMIN_KEY` to a generated token, starts the app on `TestServer` through `PspsServer.BuildApp(["--dataDir", dir], b => b.WebHost.UseTestServer())`, creates one LocalFs partition `local-1` (temp dir, optional capacity) through the API, exposes `HttpClient CreateClient(string? token = null)` (default admin), `AdminToken`, `DataDir`, `PartitionDir(name)`, `Task<string> CreateKeyAsync(ApiScope)`, `Task RestartAsync()` (dispose app, rebuild over the same `DataDir` — used by later milestones), `Task<Partition> AddLocalFsPartitionAsync(string name, long? capacity)`.

- [ ] Tests: PUT/GET round trip with byte equality and headers (`ETag` = quoted MD5, `X-Psps-Sha256`, `X-Psps-Partition: local-1`, `Last-Modified`); HEAD; `Range` 206 and 416; `If-None-Match` 304; PUT without Content-Length → 411; PUT to `/x.txt` → 400 InvalidPath with envelope + `requestId` echoed from `X-Request-Id`; PUT with wrong `X-Psps-Sha256` → 422 and nothing left on disk (no `.psps-upload-*` file, no node); `If-None-Match: *` on existing → 412; overwrite → 200 and old bytes gone; mkdir -p via `POST /v1/folders` then list with cursor paging (limit 2 over 5 children); recursive list; move file + folder (files readable at new paths, provider directory mirrors new tree); copy file; delete file 204 then 404; delete non-empty folder without `recursive` → 409; `DELETE …permanent=true` with an `rw` key → 403; no auth → 401 envelope; `ro` key PUT → 403; revoked key → 401; `GET /v1/status` totals; partitions CRUD incl. `config` redaction (LocalFs has no secrets; assert the object is returned and `path` visible), removing a partition with blobs → 409, `force=true` → 204; `/readyz` 200; provider mirror: after uploading `/photos/2025/a.jpg` the file exists at `<PartitionDir>/ps-ps/photos/2025/a.jpg` with identical bytes.
- [ ] Gate green (expect ≥ 30 integration tests here). Commit `M1.6: integration tests — files, auth, partitions, path validation`.

## Task 7: Client and CLI

**Files:** `src/Psps.Client/{PspsClient.cs, PspsApiException.cs, Models.cs}`; `src/Psps.Cli/{Program.cs, CliEnvironment.cs, ExitCodes.cs, Profiles.cs, RemotePath.cs, Output.cs, Commands/{ServeCommand,ProfileCommands,StatusCommand,LsCommand,StatCommand,CatCommand,MkdirCommand,MvCommand,RmCommand,CpCommand,PartitionCommands,AuthCommands}.cs}`; tests `tests/Psps.Server.Tests/Cli/{CliTests.cs}` using the factory's `HttpClient` through `CliEnvironment.HttpClientFactory`, and `tests/Psps.Core.Tests/Cli`? No — CLI unit tests for `Profiles` and `RemotePath` go in a new `tests/Psps.Cli.Tests`? Keep it simple: put `ProfilesTests`/`RemotePathTests` in `Psps.Server.Tests/Cli/` (it already references the CLI project — add `<ProjectReference Include="../../src/Psps.Cli/Psps.Cli.csproj" />`).

**Interfaces:** `PspsClient(HttpClient http)` methods: `GetStatusAsync`, `ListAsync(path, recursive, cursor, limit)`, `StatAsync(path)`, `DownloadAsync(path, ByteRange?)` → `DownloadResponse(Stream, long Length, string ETag, string Sha256, string Partition, string ContentType, DateTimeOffset LastModified)`, `UploadAsync(path, Stream, long length, UploadOptions)` → `NodeModel` + `Created`, `MoveAsync`, `CopyAsync`, `MkdirAsync`, `DeleteAsync(path, recursive, permanent)`, `ListPartitionsAsync`, `GetPartitionAsync`, `AddPartitionAsync(PartitionCreateModel)`, `RemovePartitionAsync(id, force)`, `ListKeysAsync`, `CreateKeyAsync(name, scope)` → token, `RevokeKeyAsync`. All non-2xx → `PspsApiException(HttpStatusCode Status, string Code, string Message, JsonElement? Details, string? RequestId)`. Models are records in `Models.cs` mirroring the REST JSON (`NodeModel`, `PageModel<T>`, `PartitionModel`, `ApiKeyModel`, `StatusModel`, `ErrorEnvelope`).

- [ ] Tests first: `RemotePath.Parse("ps:/a/b")` → remote; `"./x"` → local; `Profiles` round trip in a temp file; CLI `mkdir`, `cp local→remote` (single-shot), `ls`, `ls -l`, `ls -R`, `stat`, `cat` (bytes equal), `mv`, `cp remote→local`, `rm`, `--json` outputs valid JSON, exit code 3 for missing path, 6 for bad key, 2 for usage error; `partition add localfs --name x --path <dir>` / `list` / `show` / `remove`; `auth key create --name t --scope ro` prints the token once, `list` shows prefix only, `revoke`; `auth key create --data-dir <dir>` works **without a server** (opens the index directly through `Psps.Index` — the CLI already references Server which references Index).
- [ ] Implement with System.CommandLine 2.0 (`Option<T>`, `Argument<T>`, `SetAction`); human output = aligned columns (`ls -l`: size, mtime, name; `-R` prints paths); `cp` streams with `FileStream` → `UploadAsync` and prints a single-line progress on stderr when stderr is a TTY; `cp` picks single-shot only in M1 (resumable in M3); `cat` copies to stdout as bytes; `serve` unchanged. Exit codes via `ExitCodes.From(PspsApiException)`.
- [ ] Gate green. Commit `M1.7: client library and CLI (serve, profile, status, ls, stat, cat, mkdir, mv, rm, cp, partition, auth key)`.

## Task 8: Acceptance — 1 000-file round trip and 1 GiB perf smoke

**Files:** `tests/Psps.Server.Tests/Acceptance/ThousandFilesTests.cs`, `tests/Psps.Server.Tests/Perf/LargeTransferTests.cs`.

- [ ] `ThousandFilesTests`: generate 1 000 small files (1–64 KiB random) in a nested local tree (depth 4, 10 dirs per level as needed), `cp -r ./tree ps:/vol` via the in-process CLI, then `ls -R` output equals the sorted local relative paths, download every file via `cat` and compare bytes, and walk `<PartitionDir>/ps-ps/vol` asserting the same relative paths and sizes exist (mirror invariant).
- [ ] `LargeTransferTests` `[Trait("Category","Perf")]`: start a **real Kestrel** on `http://127.0.0.1:0` via `PspsServer.BuildApp` (the factory gets a `UseKestrel` option) so the bytes really cross a socket; upload a 1 GiB deterministic pseudo-random stream (do not allocate it; generate on the fly with a seeded `Random`-fed `Stream`), download it and compare a running SHA-256 against the upload's; assert `Process.GetCurrentProcess().PeakWorkingSet64 < 300 MiB` measured as (peak after − peak before the transfer must not grow by more than 300 MiB, since the test host itself has a baseline) — record both numbers in the test output.
- [ ] Run: `dotnet test -- --filter-trait "Category=Perf"` and the default run; count total tests (must be ≥ 60).
- [ ] Update this file's "Acceptance" section with the numbers. Commit `M1.8: acceptance tests — 1000-file round trip, 1 GiB perf smoke`.

## Acceptance (fill in at the end)

| Criterion | Result |
|---|---|
| 1 000 files via CLI, `ls -R` matches, bytes identical, provider mirrors tree | Pass — `Acceptance/ThousandFilesTests` (27.9 s on the dev machine): set-equality on `ls -R`, per-file SHA-256 via `cat`, provider walk paths+sizes, `/v1/status` used bytes |
| `dotnet test` ≥ 60 tests | 343 tests, 0 failed, 0 skipped, 0 warnings (2026-09-04) |
| 1 GiB upload+download, peak working set growth < 300 MiB | Pass — `Perf/LargeTransferTests` over real Kestrel: growth 85.7 MiB (59.8 → 145.5 MiB), upload 7.66 s (133.7 MiB/s), download 2.06 s (497 MiB/s) |

Review history: every task got a spec+quality review; Tasks 3, 4 (4 rounds), 5, 6, 7 needed fix rounds. Deferred minors and rulings are in the SDD ledger and summarised in the M1 closing commit.

## Rulings made during execution (controller decisions, in order)

- | T1 self | Errors table says "LengthRequired(411)… → 400 except … LengthRequired 411" | Ruling: LengthRequired maps to 411 — wording slip — cost if wrong: one status code |
- | T1 self | `IOAuthFlow` is an empty placeholder interface | Ruling: keep — DS §5 names it on the factory; M7 fills it — cost: none |
- | T3 self | `LocalFsUploadSession.CompleteAsync` recomputes MD5 by re-reading the file (interim until M3 hashing) | Ruling: acceptable interim, must carry a comment naming M3 — cost: extra read on resumable completes in M1 only |
- | T1 self | `VirtualPath.RelativeTo` listed then dropped | Ruling: dropped for M1 |
- Task 4: Ruling: FK ordering fixed in Core (node w/o blob → blob → node.BlobId; reverse on delete), fakes enforce FKs — not deferrable FKs in schema — cost if wrong: extra UPDATE per upload.
- Task 4: Ruling: IStorageAdapter.MoveAsync overwrites an existing destination (documented on the interface); UploadService drops the explicit pre-move delete — cost if wrong: an adapter that refuses overwriting moves breaks overwrite uploads (contract suite must keep the "move onto existing overwrites" test).
- Task 4: Ruling: IBlobRepository gains StreamByPartitionAsync and GetByIdsAsync (Core interface + Index + fake) — cost: small interface growth.
- Task 4: Ruling: CopyAsync refuses non-Active partitions (ReadOnly → PartitionReadOnly) and uses temp+move — cost: copies on readonly partitions need dedup (M3) to work.
- Task 4: Ruling: superseded objects (overwrite by upload/move/copy) are deleted only after the replacement is in place and the index committed; same-partition moves rely on MoveAsync overwrite — cost if wrong: transient double storage between move and delete.
- Task 4: Ruling: overwrite-move failure compensates fully (re-insert destination node+blob rows, restore used bytes) — cost if wrong: more compensation code in NamespaceService.
- Task 5: Ruling: invalid Range syntax is ignored (full 200); only syntactically valid but unsatisfiable → 416. contracts.md sentence "invalid/unsatisfiable → 416" is corrected to this — cost if wrong: one status code on malformed Range headers.
- Task 5: Ruling: insecure-transport check fails closed on null remote IP; PspsFactory sets Server:AllowInsecure=true; Task 6 adds a test that a non-loopback plain-HTTP peer gets 403 when AllowInsecure=false — cost: none.
- Task 5: Ruling: JSON body cap via RequestSizeLimitAttribute metadata (Kestrel-enforced), 413 envelope code PayloadTooLarge — cost: one new error code beyond FS §15's non-exhaustive list.
- Task 6: Ruling: the folder-move cleanup defect is fixed now (small Core change + un-skip test) rather than deferred to M6 — cost: none. Fix dispatched in parallel with the Task 6 review (reviewer reads a static diff; the fixer edits Core + the skipped test only).
- Task 6: Ruling: Task 7 implementer dispatched in parallel with the Task 6 re-review (reviewer is read-only; one implementer at a time is preserved) — cost if wrong: a Task 6 fix round would queue behind Task 7.
- Ruling: C1 fixed by containment check in LocalFs + Windows-only hostile-segment rejection in the adapter (PathRules unchanged, namespace stays spec-portable) + docs/providers/localfs.md — cost if wrong: names legal in the spec are unstorable on Windows LocalFs partitions (documented).
- Ruling: I3 — PutResult/ObjectInfo gain ProviderHashKind (DS §5 updated + ADR-0016) — cost: small record change across adapters/fakes.
- Ruling: I4 — SimplePlacement returns a candidate list; UploadService gets PrepareAsync + candidate loop now; M2 T3 swaps the engine in — cost: some rework in M2 T3 either way.
- Ruling: I6 — short-read detection moves into DownloadService (LengthCheckedReadStream) so Core flags the blob; endpoint aborts — cost: none.
- Ruling: I8 — Server:Listen is the fallback for urls; ServeCommand passes --urls only when --listen given — cost: none.
- Final fix wave committed (5d9cc1a, 455/455 green, gate green). Deviation accepted as Ruling: SimplePlacement.ChooseAsync returns Active partitions ranked by free space (override → one) so the prepare-loop fallback is testable — cost: none (M2 T3 replaces it). Controller edit: deploy/Dockerfile no longer hard-codes --listen (M1.9.1). Scoped re-review dispatched (opus) on review-5ac2419..5d9cc1a.diff.

## Deferred minors carried forward

- Task 1: minor (deferred): PathRules.ValidateName rejects DEL/C1 via char.IsControl (stricter than FS §3.1)
- Task 1: minor (deferred): InvalidPathException.Reason adds "NotAbsolute"/"InvalidVolumeName" beyond the brief vocabulary (carry to Server error mapping — Reason is free text)
- Task 1: minor (deferred): MasterKey keeps caller's byte[] by reference (no defensive copy)
- Task 1: minor (deferred): HashingStream/LengthEnforcingStream duplicate read-only Stream boilerplate
- Task 2: minor (deferred): Base64UrlCursor.Decode throws raw FormatException on malformed cursor (carry to Task 5: Server must map bad cursor -> 400 Validation)
- Task 2: minor (deferred): Settings/SchemaMeta repos bypass SaveChangesMappingUniqueViolationAsync
- Task 2: minor (deferred): auto FK index IX_blobs_holder_node_id not lowercase-named; nodes.name has no explicit BINARY collation (default is BINARY)
- Task 3: minor (deferred): BoundedReadStream sync Read is sync-over-async fallback; "localfs" literal duplicated in 5 files; OpenReadAsync does not clamp End>length or guard End<Start (Core validates ranges — Task 4 DownloadService must do so); ComputeUsedBytes walks whole tree per quota call
- Task 3: minor (deferred): no contract test for content-stream fault on WritePartAsync (PutAsync has one)
- Task 4: minor (deferred): ExpectedSha256 not forwarded to PutOptions; AddAsync leaves HealthOk/HealthCheckedAt unset; Redact returns ciphertext for unknown provider; FromHexString unguarded in ApiKeyService; repeated DeleteFolderIfEmptyAsync; non-live nodes orphaned by folder delete (revisit M6 trash/M8 rescan); float headroom math; InMemoryIndex.UpdateAsync uniqueness
- Task 4: minor (deferred): no server-side-copy-branch failure test; no Index tests for GetByIdsAsync/StreamByPartitionAsync; ToNodeInfosAsync loads partitions even for folder-only pages
- Task 5: minor (deferred): ApiKeyJson.Token null on non-create; Bearer compare ordinal; weak ETag not stripped; RangeHeader culture parse; 413 code; folders double stat; Sources.Clear() uncommented
- Task 6: minor (deferred): AddLocalFsPartitionAsync returns JsonElement (defensible); 422 test guards temp-dir assertion; TransportAndRestartTests boots an unused class factory; no positive X-Psps-Partition override test to a second healthy partition
- Task 7: minor (deferred): single-file sha mismatch leaves corrupt file; unquoted profile table names; cp resolves connection before direction check; missing key → 6 not 2; Ctrl-C prints trace; cat does not dispose OpenStdout stream; HttpClient per invocation undisposed; profile use <typo> creates empty profile; remote→remote cp -r untested; optional CopyStreams.cs split
- Task 8: minor (deferred): perf memory growth reliable only when the Perf trait runs alone (CI does); SeededRandomStream ignores ct
- Task 7: minor (deferred): Profiles.Save leaves a .tmp file if write/chmod/move throws midway; remote→remote cp passes source sha as expected hash (no client-side re-verify)

## Final review

- Whole-milestone review (opus) found 2 critical + 6 important cross-cutting items; all fixed in `M1.9` (455 tests) and verified by a scoped re-review (16/16 addressed). Container smoke: build, `--version`, `/healthz`, `/readyz` all pass.
- Residuals for M2+: copy path stores `ProviderHash` fallback without a kind (fix when a second adapter lands); LocalFs containment is lexical (symlinks inside the root are trusted — document); relative `path` in LocalFs config is fail-closed after a CWD change (enforce absolute at add time); `Cache=Shared` revisit at M6.
