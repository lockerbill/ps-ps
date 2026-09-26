# ps-ps — Personal Storage Proxy Server: Design Specification

Version 1.0 · 2026-09-03 · Status: approved for implementation

This document describes **how** ps-ps is built. It assumes the reader has [FUNCTIONAL_SPEC.md](FUNCTIONAL_SPEC.md) (referred to as **FS §n**) open. Where the two disagree, the functional spec wins and this document must be corrected.

Target: **.NET 10**, C# 14, ASP.NET Core minimal APIs, single container. Everything an implementing agent needs to make choices without asking is here; anything marked *(agent's choice)* may be decided freely within the stated constraints.

---

## 1. Architecture overview

```
                       ┌──────────────────────────── psps (one process) ─────────────────────────────┐
  CLI / SDKs  ──REST──▶│  Psps.Server                                                                 │
  rclone/aws  ──S3───▶ │   ├─ Api.Rest         (minimal API endpoints, /v1/*)                         │
  browser     ──/s/──▶ │   ├─ Api.S3           (S3 XML protocol, SigV4 auth, bucket/key ⇄ path)       │
                       │   ├─ Api.Share        (/s/{token})                                           │
                       │   └─ Hosting          (auth middleware, request id, rate limit, metrics)     │
                       │            │                                                                 │
                       │            ▼                                                                 │
                       │  Psps.Core  (application services — no HTTP, no EF, no provider SDKs)        │
                       │   ├─ Namespace        (paths, nodes, folders, move/copy/delete)              │
                       │   ├─ Transfer         (upload/download pipelines, hashing, part buffer)      │
                       │   ├─ Placement        (rules, candidate selection, reservations)             │
                       │   ├─ Blobs            (dedup, canonical promotion, integrity state)          │
                       │   ├─ Trash · Shares · Rebalance · Index (snapshot/restore/rescan)            │
                       │   ├─ Jobs             (queue, runner, checkpoints)                           │
                       │   └─ Abstractions     (IStorageAdapter, IIndex*, IClock, ISecretProtector)   │
                       │            │                          │                                      │
                       │            ▼                          ▼                                      │
                       │  Psps.Index (EF Core + SQLite)   Psps.Adapters.*  (GoogleDrive, S3, OneDrive,│
                       │                                   Dropbox, LocalFs — one assembly each)      │
                       └──────────────────────────────────────────────────────────────────────────────┘
                                                                 │
                                        Google Drive API · S3 endpoints · MS Graph · Dropbox API · disk
```

Principles:

1. **Core is pure.** `Psps.Core` references no ASP.NET, EF, or provider SDK types; it depends on interfaces. This is what makes the placement engine, dedup logic and job runner unit-testable without I/O.
2. **One adapter, many partitions.** An adapter is a factory: `IStorageAdapterFactory.CreateAsync(PartitionConfig, ct)` returns an `IStorageAdapter` bound to one account. Instances are cached per partition and disposed on config change.
3. **Stream everything.** No API layer or service materialises a file in memory or on disk. The only disk buffering is the bounded multipart part buffer (§6.3).
4. **Index is the truth for the namespace; the provider is the truth for bytes.** Every read of content goes to the provider; every listing goes to the index. Reconciliation (rescan/scrub) is explicit, never implicit.
5. **Failures are typed.** Adapters translate provider errors into `StorageException` subtypes (§5.4) so Core can decide retry / fallback / fail without knowing the provider.

---

## 2. Solution layout

```
ps-ps/
├── CLAUDE.md                       # agent conventions (repo root)
├── docs/                           # this spec set
├── Directory.Build.props           # net10.0, nullable, warnings-as-errors, ICU globalization (ADR-0015)
├── Directory.Packages.props        # central package versions
├── psps.sln
├── src/
│   ├── Psps.Core/                  # domain + application services + abstractions
│   ├── Psps.Index/                 # EF Core DbContext, entities, migrations, repositories
│   ├── Psps.Adapters.LocalFs/
│   ├── Psps.Adapters.S3/           # AWSSDK.S3
│   ├── Psps.Adapters.GoogleDrive/  # Google.Apis.Drive.v3 + Google.Apis.Auth
│   ├── Psps.Adapters.OneDrive/     # Microsoft.Graph (or raw HttpClient — agent's choice, see §7.4)
│   ├── Psps.Adapters.Dropbox/      # Dropbox.Api or raw HttpClient
│   ├── Psps.Server/                # ASP.NET Core host, REST + S3 + share endpoints, DI wiring
│   ├── Psps.Cli/                   # System.CommandLine; also hosts `psps serve` by referencing Psps.Server
│   └── Psps.Client/                # typed REST client used by the CLI and tests
├── tests/
│   ├── Psps.Core.Tests/            # pure unit tests (placement, paths, dedup state machine, SigV4 canonicalisation)
│   ├── Psps.Index.Tests/           # repository tests on a temp SQLite file
│   ├── Psps.Adapters.Contract/     # the adapter contract test suite (abstract class) + LocalFs + MinIO runs
│   ├── Psps.Adapters.Live/         # opt-in tests against real accounts (env-gated, never in CI by default)
│   ├── Psps.Server.Tests/          # WebApplicationFactory end-to-end over LocalFs partitions
│   └── Psps.S3Conformance/         # runs rclone / aws-cli in a container against the server
├── deploy/
│   ├── Dockerfile                  # multi-stage, publishes Psps.Cli as `psps`
│   ├── docker-compose.yml          # psps + caddy (+ minio for local dev)
│   └── Caddyfile
└── .github/workflows/ci.yml
```

Package baseline (pin exact versions in `Directory.Packages.props`; *(agent's choice)* of minor versions): `Microsoft.EntityFrameworkCore.Sqlite`, `AWSSDK.S3`, `Google.Apis.Drive.v3`, `Google.Apis.Auth`, `Polly` (v8, `Microsoft.Extensions.Http.Resilience`), `System.CommandLine`, `Serilog.AspNetCore`, `prometheus-net.AspNetCore`, `Testcontainers` + `Testcontainers.Minio`, `xunit`, `FluentAssertions`, `NSubstitute`. Avoid heavyweight frameworks (MediatR, AutoMapper) — plain services and records.

---

## 3. Core domain model

### 3.1 Paths

`readonly record struct VirtualPath` — always absolute, NFC-normalised, no trailing slash except root. Construction goes through `VirtualPath.Parse(string)` which applies FS §3.1 and throws `InvalidPathException`. Members: `Parent`, `Name`, `Segments`, `Volume` (first segment or null for root), `IsRoot`, `IsVolume`, `Append(name)`, `RelativeTo(ancestor)`, `ToProviderPath()` (drops leading slash → `ProviderPath`).

`readonly record struct ProviderPath` — path relative to a partition root, `/`-separated, no leading slash. Adapters never see `VirtualPath`. Adapters are handed `ProviderPath` and internally prefix `root`.

### 3.2 Entities (index)

Names below are the EF entity names; table names are snake_case plural. Ids are a short type prefix plus a ULID, stored as text (`p_` partitions, `n_` nodes, `b_` blobs, `u_` uploads, `r_` rules, `k_` api keys, `sh_` shares, `j_` jobs, `rp_` rebalance plans, `is_` index snapshots, `rv_` reservations) — sortable, no coordination, and self-describing in logs. All timestamps are UTC `INTEGER` unix-ms.

**partitions** — `id`, `name` (unique), `provider`, `root`, `state`, `capacity_bytes` (nullable → provider-reported), `capacity_override_bytes` (nullable), `capacity_shrunk_bytes` (nullable → the cap the upload path records after a provider quota error, cleared by the next successful health check; the *effective* capacity is `min(capacity_override_bytes ?? capacity_bytes, capacity_shrunk_bytes)`, null only when all three are null — `PartitionCapacity.EffectiveCapacityBytes`), `used_bytes`, `reserved_bytes`, `provider_used_bytes` (nullable), `headroom_bytes`, `headroom_percent`, `priority`, `tags` (JSON array), `config_json` (provider config, secrets encrypted per §9.1), `health_ok`, `health_checked_at`, `health_error`, `auth_failure`, `created_at`, `updated_at`, `drained`.

**nodes** — `id`, `parent_id` (nullable for volumes; FK nodes), `name`, `kind` (0 folder, 1 file), `path` (materialised absolute path; unique among `state = live`), `state` (0 live, 1 trashed, 2 missing), `size`, `content_type`, `mtime`, `created_at`, `updated_at`, `blob_id` (nullable FK blobs), `is_canonical`, `user_meta_json` (S3 `x-amz-meta-*`), `trashed_at`, `trash_original_path`, `trash_reason`, `trash_provider_ref`.
Indexes: `(parent_id, name)` unique where live; `(path)` where live; `(state, trashed_at)`; `(blob_id)`.

**blobs** — `id`, `sha256` (hex), `md5` (hex), `size`, `etag`, `provider_hash_kind` (nullable: `md5|sha256|quickxor|dropbox|composite-etag`), `provider_hash` (nullable — the value M8's metadata scrub compares against what `StatAsync` returns, so it follows the object: a move or server-side copy that rewrites it on the provider updates both fields from the adapter's `TransferResult`, while `etag` stays the client-visible value recorded at completion and no move ever changes it, §7.2/FS §6.4), `partition_id` FK, `provider_ref` (JSON; adapter-specific: Drive file id, S3 key, path), `holder_node_id` FK nodes — the node, **live or trashed**, whose location the physical object currently occupies (never null while `ref_count > 0`; equals the canonical live node when one exists, otherwise a trashed node whose `.psps-trash/` slot holds the object), `ref_count` (live + trashed nodes referencing the blob), `created_at`, `last_verified_at`, `verify_status`, `verify_detail`.
Indexes: `(sha256, size)`; `(partition_id)`; `(verify_status)`.

**reservations** — `id`, `partition_id` FK, `bytes`, `owner_kind` (`request` | `upload` | `job`), `owner_id` (nullable for `request`), `created_at`. `partitions.reserved_bytes` is a cached sum of this table.

**uploads** — `id`, `kind` (rest|s3), `path`, `partition_id`, `declared_size` (nullable), `expected_sha256`, `content_type`, `mtime`, `user_meta_json`, `part_size`, `next_part`, `bytes_received`, `hash_state` (BLOB: serialised incremental SHA-256 + MD5 state after the last **forwarded** part, ≤ 256 bytes), `provider_session_json` (adapter-serialised resumable state, wrapped by `LeasedAdapter` as `{"folderLeaseTarget": <provider path>, "adapterState": <the adapter's own string>}` so a resumed session can retake its folder lease — the adapter only ever sees its own string back, and a row without the wrapper resumes unchanged; §5.2, ADR-0024), `overwrite`, `api_key_id`, `s3_upload_id` (nullable, client-visible id for S3), `temp_path` (provider path of the temporary object; also recoverable from `provider_session_json`, stored explicitly for direct cleanup/abort access), `reservation_id` (nullable; the `owner_kind = upload` reservation backing this session's declared size, when known at begin time), `created_at`, `last_activity_at`, `expires_at`.

**upload_parts** — `upload_id` FK, `part_number`, `size`, `md5` (of the part, for the S3 composite ETag), `status` (buffered|forwarded), `buffer_file` (nullable). PK `(upload_id, part_number)`.

**placement_rules** — `id`, `ordinal`, `name`, `enabled`, `match_json`, `targets_json`, `fallback`.

**api_keys** — `id`, `name`, `prefix` (8 chars, indexed), `hash` (SHA-256 of full key, hex), `scope`, `created_at`, `last_used_at`, `revoked_at`.

**s3_credentials** — `id`, `name`, `access_key_id` (unique), `secret_encrypted`, `scope`, `created_at`, `last_used_at`, `revoked_at`.

**shares** — `id`, `token_hash` (SHA-256 of the token, hex), `node_id` FK (ON DELETE CASCADE: a share is a link to user data, never user data itself, so a purged node takes its dangling shares with it rather than being refused by them), `expires_at` (exclusive), `max_downloads` (nullable = unlimited), `downloads` (default 0), `password_hash` (nullable, Argon2id PHC string), `created_at`, `revoked_at`, `last_access_at`. Indexes: unique `(token_hash)` — the only lookup the public route makes — and `(node_id)`.

**jobs** — `id`, `kind`, `status`, `params_json`, `progress_json`, `checkpoint_json`, `error`, `partition_ids_json` (partitions the job performs I/O against; used for per-partition exclusivity), `locked_prefixes_json` (virtual path prefixes under which writes are refused with `JobConflict` while the job is queued or running; used by folder move/copy/delete), `result_json` (nullable; the report a SUCCEEDED handler left behind — a rescan's counts, a drain's totals, a snapshot's name — written by the same conditional `running → succeeded` write, and surfaced by the API as `result`), `created_at`, `started_at`, `finished_at`, `cancel_requested`.

**rebalance_plans** — `id`, `mode`, `moves_json`, `created_at`, `expires_at`, `applied_job_id`. Index: `(expires_at)`. The expiry sweep deletes rows with `applied_job_id IS NULL` once `expires_at` has passed: an applied plan is kept as the job's record, because the `rebalance` job re-reads its plan on every attempt and a run resumed after a crash is easily older than the hour. A second retention rule keeps the table from growing one row per rebalance for ever: an applied plan whose job is TERMINAL (`succeeded` · `failed` · `cancelled`) and which is older than `RebalancePlan.AppliedRetention` (7 days) is swept by the same pass — long enough for an operator to look back at what a sweep moved, short enough that the table stays a working set.

**index_snapshots** — `id`, `partition_id` FK (ON DELETE CASCADE: a snapshot row records a backup, never user data, so it must not be what refuses a partition removal), `name` (the object's file name, `psps-index-<yyyyMMddTHHmmssZ>.db.gz`; the same snapshot carries the same name on every partition it was written to, which is what lets a restore ask for one by name), `provider_ref`, `size`, `created_at`. Index: `(partition_id, created_at)`.

**settings** — `key` PK, `value_json`, `updated_at`. Runtime-tunable settings (FS §18) override file/env config when present.

**schema_meta** — `key`, `value` (index format version, master-key fingerprint, instance id).

### 3.3 Invariants (enforced in Core, asserted in tests)

- A live file node has exactly one blob. A blob with `ref_count > 0` has exactly one **holder** (`holder_node_id`): if any live node references the blob, the holder is a live node and `is_canonical = true` on exactly that node; otherwise the holder is one of the trashed nodes and the object sits in that node's `.psps-trash/<nodeId>/` slot. `blobs.provider_ref` always locates the object at the holder's location.
- `partitions.used_bytes == Σ blobs.size where partition_id = p` (including blobs whose nodes are all trashed). Recomputed by rescan; drift is logged.
- `partitions.reserved_bytes == Σ reservations.bytes where partition_id = p`. Reservations of `owner_kind = request` (single-shot uploads, which have no `uploads` row) are dropped at startup; `upload` reservations are dropped when their `uploads` row is gone; `job` reservations are dropped when their job is not queued/running.
- Writes under a path prefix listed in any queued/running job's `locked_prefixes_json` are refused (`JobConflict`); the check happens inside the same transaction that performs the write.
- `nodes.path` equals the path derived from walking `parent_id`; both are stored because listing needs `parent_id` and lookups need `path`. Moves rewrite `path` for the subtree in one transaction (`UPDATE nodes SET path = new || substr(path, length(old)+1) WHERE path = old OR path LIKE old || '/%'`).

---

## 4. Index (Psps.Index)

- SQLite via EF Core; connection string `Data Source=<dataDir>/psps.db;Cache=Shared;Pooling=true`. On open: `PRAGMA journal_mode=WAL; synchronous=NORMAL; foreign_keys=ON; busy_timeout=5000; mmap_size=268435456`.
- **Single writer discipline**: SQLite serialises writers. Keep transactions short: never hold a transaction open across a provider call. Pattern for uploads: (a) tx1 create reservation (and, for resumable uploads, the upload row); (b) stream to provider with no tx; (c) tx2 create blob/node, release reservation, delete upload row. If the process dies between (b) and (c), startup reconciliation (§4.1) drops orphaned reservations and, for resumable uploads, leaves the session resumable until it expires (a crash inside a part's forward/commit window costs that one part, which the client re-sends — §6.2, ADR-0017); the temporary object is collected by `upload-cleanup`.
- Migrations: EF Core migrations checked in; applied automatically at startup (`readyz` fails until done). Never edit an applied migration.
- Repositories are thin: `INodeRepository`, `IBlobRepository`, `IPartitionRepository`, `IUploadRepository`, `IJobRepository`, … each exposing the queries Core needs. No generic repository. Core services take `IUnitOfWork` (`BeginTransactionAsync`) for the multi-table writes. A repository may itself take `IUnitOfWork` when one of its operations must be atomic across several statements regardless of the caller (reservation compare-and-update, atomic rule-set replacement); nested calls join the ambient transaction on the same `DbContext`, so services can still wrap such calls. Plain repositories stay transaction-free and let services orchestrate.
- Listing pagination: cursor = base64url of `(name)` of the last item; query `WHERE parent_id = ? AND state = 0 AND name > ? ORDER BY name LIMIT ?`. Recursive listing uses `path > ? AND path < ?||'0'` on the materialised path with the same cursor idea on `path`. Ordering is `BINARY` collation (byte order) to match S3.
- **S3 listing range** — `INodeRepository.ListLiveByPathRangeAsync`, the query behind `ListObjects`/`ListObjectsV2`: live non-volume nodes of one kind inside a half-open key window, `WHERE state = 0 AND kind = ? AND parent_id IS NOT NULL AND path >= ? AND path < ? ORDER BY path LIMIT ?`. `BINARY` again, so the rows arrive in exactly S3's key order, and the bucket itself is never one of its own entries. Folders compare and order on `path || '/'` rather than `path`, because a folder is listed under the key `<relative path>/`: `/b/2025-x` must come before `/b/2025` exactly as `2025-x/` comes before `2025/` (`-` 0x2D < `/` 0x2F), which plain path order gets backwards — and backwards is not merely a reordering, it lets a delimiter listing emit the common prefix `2025/`, skip forward past that subtree, and drop `/b/2025-x` from the listing altogether. Redundant plain-`path` bounds sit beside the key bounds (they are implied by them) so `ix_nodes_path` stays usable as a range seek instead of the expression forcing a scan.
- **Snapshot**: `VACUUM INTO '<tmp>'` (consistent, online), then gzip, then upload via the adapter. `VACUUM INTO` takes no bound parameters — its argument is a SQL string literal — so the destination is quoted by doubling single quotes and a path holding a NUL is refused. It lives behind `IIndexExporter` (Core) implemented by `Psps.Index.SqliteIndexExporter`, which opens a raw connection of its own via `IndexInitializer.OpenConnectionAsync`, because Core knows nothing about SQLite. Restore: stop services, replace `psps.db`, re-open, verify `schema_meta.master_key_fingerprint` matches the loaded master key (otherwise fail loudly: secrets undecryptable).
- **Read-only connections skip `journal_mode`.** It is the only pragma above that writes to the file, and EF Core probes for the database's existence on a connection it opens with `Mode=ReadOnly`. A restored index is the one file that is not already in WAL mode — `VACUUM INTO` writes its copy in SQLite's default journal mode — so applying the pragma on that probe fails the whole start with "attempt to write a readonly database". The writable connection that opens immediately afterwards sets WAL.

### 4.1 Startup reconciliation

In order: apply migrations → load master key → verify fingerprint → drop orphaned `reservations` per §3.3 and recompute `reserved_bytes` → enqueue one `upload-cleanup` job (expired `uploads` rows, stale part-buffer files, and — per partition — `.psps-upload-*` temporaries older than `upload.sessionTtl` that no `uploads` row references) → mark any `running` job as `queued` (jobs resume from `checkpoint_json`) → schedule health checks → ready.

---

## 5. Storage adapter contract (Psps.Core.Abstractions)

```csharp
public interface IStorageAdapterFactory
{
    string ProviderKind { get; }                       // "gdrive" | "s3" | "onedrive" | "dropbox" | "localfs"
    JsonSchema ConfigSchema { get; }                   // validates partition config_json
    Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct);
    // Optional OAuth support:
    IOAuthFlow? OAuth { get; }                         // null for s3/localfs
    IReadOnlyList<string> ValidateConfig(JsonObject config) => [];   // provider-specific checks beyond the schema (e.g. LocalFs requires an absolute path); problems → 400 Validation at partition add
}

public interface IStorageAdapter : IAsyncDisposable
{
    AdapterCapabilities Capabilities { get; }

    Task<HealthResult>  CheckHealthAsync(CancellationToken ct);           // cheap; also returns quota
    Task<QuotaInfo>     GetQuotaAsync(CancellationToken ct);              // capacity/used or Unknown

    Task<ObjectInfo?>   StatAsync(ProviderPath path, CancellationToken ct);
    IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct);

    Task<Stream>        OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct);

    // Single request upload; `length` always known. Returns provider ref + provider hash if any.
    Task<PutResult>     PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct);

    // Resumable / multipart. Session state must be serialisable so it survives restarts.
    Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct);
    Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct);

    Task<ProviderRef>   MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);   // rename/move within account
    Task<ProviderRef>   CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct);   // server-side if supported, else throws NotSupported and Core streams
    Task               DeleteAsync(ProviderRef @ref, CancellationToken ct);                  // idempotent (NotFound is success)
    Task               EnsureFolderAsync(ProviderPath folder, CancellationToken ct);         // mkdir -p
    Task               DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct);
}

public interface IUploadSession : IAsyncDisposable
{
    long   BytesAccepted { get; }
    int    NextPartNumber { get; }               // for ordered providers
    bool   SupportsUnorderedParts { get; }        // mirrors capability
    Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct);
    Task             RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct);  // §6.2, ADR-0017
    Task<PutResult>  CompleteAsync(CompleteOptions options, CancellationToken ct);   // options carry part list/etags for S3
    Task             AbortAsync(CancellationToken ct);
    string           Serialize();                 // JSON, stored in uploads.provider_session_json
}

[Flags] public enum AdapterCapabilities
{
    None = 0,
    UnorderedParts      = 1 << 0,   // S3 multipart
    ServerSideMove      = 1 << 1,   // rename without data copy (Drive, OneDrive, Dropbox, LocalFs; S3 = copy+delete internally but still "server side")
    ServerSideCopy      = 1 << 2,
    ReportsQuota        = 1 << 3,
    RangeRead           = 1 << 4,
    ProviderMd5         = 1 << 5,   // stat returns MD5 (Drive, S3 single-part)
    ProviderSha256      = 1 << 6,
    ProviderQuickXor    = 1 << 7,   // OneDrive
    ProviderDropboxHash = 1 << 8,
    PreservesMtime      = 1 << 9,   // can store modified time natively
    CaseSensitive       = 1 << 10,
    RequiresUploadLength = 1 << 11, // resumable upload must declare its total size up front (OneDrive)
}

// ProviderHashKind names which algorithm ProviderHash is (md5|sha256|quickxor|dropbox|composite-etag),
// null when the provider returned no hash. The adapter sets it; Core copies it verbatim to
// blobs.provider_hash_kind and never infers it from the other fields (ADR-0016).
//
// Path carries the PROVIDER'S OWN spelling of the object's name, not necessarily the one StatAsync/ListAsync
// was asked for: on an adapter that does not set CaseSensitive, a lookup by a name differing only in case
// still matches (that is what "case-insensitive" means to the provider), and Path is what tells the caller
// which spelling is actually stored. This is what lets UploadPreparer's case-only-sibling guard (§7.5) tell an
// exact-case overwrite from a colliding sibling using nothing but StatAsync — segment by segment, so a folder
// on the path is compared as well as the leaf (ADR-0025).
//
// The contract suite's shared fact for this ("a stat of a differently-cased path reports the stored spelling")
// is therefore SKIPPED, not failed, on a CaseSensitive adapter (S3, LocalFs on a case-sensitive host): two
// differently-cased paths never collide there, so there is no stored spelling to reconcile and the fact has
// nothing to assert. The skip is the expected shape of running one contract suite over adapters with
// different case semantics, not a gap in coverage.
public sealed record ObjectInfo(ProviderPath Path, ProviderRef Ref, bool IsFolder, long Size, DateTimeOffset? Modified,
                                string? Md5, string? Sha256, string? ProviderHash, string? ETag,
                                string? ProviderHashKind = null);
public sealed record PutResult(ProviderRef Ref, long Size, string? Md5, string? Sha256, string? ProviderHash, string? ETag,
                               string? ProviderHashKind = null);
public sealed record QuotaInfo(long? CapacityBytes, long? UsedBytes);                 // null = unknown
public sealed record ProviderRef(string Json);                                       // opaque to Core
```

`AdapterRegistry` caches one adapter per partition, keyed by partition id + `UpdatedAt`, and hands out a lease-counting wrapper rather than the instance itself. Retiring an instance — a config edit superseded it, or `InvalidateAsync` dropped it — removes it from the cache at once but disposes it only when the last operation running on it has finished: in-flight calls, download streams still being read, and open upload sessions all hold a lease. Disposing an adapter under its own in-flight work would fail those requests and cut open downloads mid-body (S3 shares one `AmazonS3Client` across them).

### 5.1 Capability-driven behaviour in Core

| Need | If capability present | Otherwise |
|---|---|---|
| Move node | `MoveAsync` | `CopyAsync` (or stream copy) + `DeleteAsync` |
| Copy without dedup | `CopyAsync` | stream `OpenRead` → `Put` |
| Out-of-order multipart parts | buffer to disk and forward in order (§6.2–6.3); `UnorderedParts` is informational in v1 | same |
| Quota | `GetQuotaAsync` (user may still set `capacityBytes` to cap it lower) | `capacityBytes` in the adapter config is required at partition add (`400` otherwise); Core copies it to `partitions.capacity_override_bytes` on add/patch and it wins over provider-reported values |
| Metadata scrub | compare provider hash of matching kind | compare size only → `unverifiable` unless full scrub |
| mtime | set on put | stored in index only |
| Declared upload length | `UploadPreparer` skips the candidate (a rejection, not a failure) when the upload's size is unknown (FS §5.4 step 4a) | placement proceeds as usual, size known or not |
| Name collision by case | `409 Conflict`, before any provider call (ADR-0025): `UploadPreparer` stats EVERY segment of the destination below the partition root and refuses one the provider spells differently; `NamespaceService` refuses a move, copy, folder move or folder copy whose target (any segment) differs only by case — after NFC, `OrdinalIgnoreCase` — from a DIFFERENT live sibling in the index that has content on the same partition (the node being moved excluded, so a case-only rename of a file is still allowed; a case-only rename of a folder with content on a case-insensitive partition is refused, since no adapter can rename a folder in place); and `EnsureFolderAsync` accepts an existing folder only under exactly the requested spelling (§7.5) | no such check — two names differing only by case are two different objects |

### 5.2 Folder handling

Adapters MUST implement `EnsureFolderAsync` idempotently and thread-safely (concurrent uploads into the same new folder). S3 has no folders: `ListAsync(recursive:false)` synthesises them from `CommonPrefixes`, and `EnsureFolderAsync` writes an empty marker object `<key>/` so an empty folder still exists (`DeleteFolderIfEmptyAsync` removes that marker when nothing else lives under the prefix) — ADR-0018. Drive/OneDrive/Dropbox have real folders; adapters cache `ProviderPath → folder id` in memory with a bounded LRU (Drive's `files.list` by name+parent is slow and rate-limited) and invalidate on move/delete.

**Folder lease (ADR-0024).** On Drive, OneDrive and Dropbox a folder delete is recursive, so `DeleteFolderIfEmptyAsync` — list the folder, delete it if the listing was empty — would take with it anything that landed between the two calls. The `LeasedAdapter` wrapper `AdapterRegistry` hands out therefore keeps a per-instance, in-process folder lease keyed by provider path (ordinal). Every call that can create something inside a folder takes a **shared** lease on that folder and each of its ancestors (the partition root is never a key): `PutAsync`, `BeginUploadAsync` and `ResumeUploadAsync` on the target's parent chain, the session holding it until the first of complete/abort/dispose exactly as it holds its instance lease; `MoveAsync` and `CopyAsync` on the destination's parent chain (the source is an opaque ref, and removing a child can only make a listing say "not empty"); `EnsureFolderAsync` on the folder's own chain. `DeleteFolderIfEmptyAsync` takes an **exclusive** lease on the folder itself: it waits for the shared holders to leave and, while it waits or holds, no new shared lease on that folder is granted. The wait is bounded (5 s); a wait that runs out returns without calling the adapter — the same answer as a folder that is not empty, which every caller already treats as best effort. A resumed session learns its target from `provider_session_json`, which the wrapper stores as `{folderLeaseTarget, adapterState}` (§4); a row written without that envelope resumes unchanged and takes no folder lease. The lease covers the lifetime of a session OBJECT, not of an upload: between two part requests of a multi-request upload no session is open, so a delete can still land in that gap; on the three OAuth providers the temporary object does not exist until completion, so the folder can be removed from under the open upload, and what the completion then meets is provider-specific (ADR-0024, consequences).

### 5.3 Rate limiting and retries

Each adapter wraps its SDK/HttpClient with a Polly pipeline: retry with decorrelated jitter backoff on `429`, `5xx`, timeouts, and provider-specific "rate limit exceeded" reasons (Drive `userRateLimitExceeded`, `rateLimitExceeded`; Dropbox `too_many_requests` honouring `Retry-After`); max 6 attempts, cap 60 s. A per-partition concurrency limiter (Drive: 4 concurrent requests; S3: 16; OneDrive: 4; Dropbox: 4; LocalFs: unlimited) and a circuit breaker (5 consecutive failures → open 60 s, observed by Core's health service to flip `state` to `unreachable`) sit **inside** the retry: `retry( limit( break( call ) ) )`. Each attempt takes a permit and gives it back when it fails, so a call waiting out its backoff — which is not talking to the provider — never holds one; with the retry inside, a single throttled request would stall every other request on the partition for its whole retry ladder, including long-lived downloads.

The queue in front of the limiter is finite (S3: 64 waiting requests). Overflow is local backpressure, not a provider failure: it surfaces as `StorageRateLimitedException` ("S3 request queue is full"), which is retryable for the CALLER (§5.4 → `503 ProviderError retryable=true`) but is never retried inside the adapter — a queue that is full stays full for as long as the call would sit in the ladder.

The pipeline is built per ADAPTER, so it is disposed with one: the adapter's `DisposeAsync` gives back the SDK client and the pipeline, and the pipeline gives back the per-partition concurrency limiter it constructed (a timer plus the queue of callers waiting on it). Adapters are created per partition and rebuilt whenever a partition's configuration changes, so a pipeline that is never released leaks once per rebuild for the life of the process. A disposed pipeline refuses work with `ObjectDisposedException` rather than failing somewhere inside Polly. Drive's SHARED token bucket (§7.3) is not the adapter's to dispose: it belongs to `GoogleDriveRateLimiters` and to every other partition on the same OAuth client.

### 5.4 Error mapping

Adapters throw only `StorageException` subtypes:

| Exception | Meaning | Core reaction | Drive trigger (§7.3) |
|---|---|---|---|
| `StorageNotFoundException` | object/folder absent | `404` / mark missing | reason `notFound`/`fileNotFound`, or HTTP 404 |
| `StorageConflictException` | name conflict on create, or a name the provider holds under a different letter case (ADR-0025) | `409 Conflict` on REST (with `provider`, `providerStatus`, `retryable: false`), `409 OperationAborted` on S3; logged at Warning, not Error | reason `duplicate`, or HTTP 409 |
| `StorageQuotaExceededException` | provider says full | placement fallback (FS §5.4 step 6), record a capacity shrink (`capacity_shrunk_bytes`) | reason `storageQuotaExceeded`/`quotaExceeded`, or HTTP 507 |
| `StorageAuthException` | 401/403 credential problem | `unreachable` + `auth_failure` | token error (`invalid_grant` marked permanent in `Exception.Data`), reason `authError`/`insufficientFilePermissions`, or a bare HTTP 401/403 |
| `StorageRateLimitedException` | after retries exhausted | `503 ProviderError retryable=true` | reason `userRateLimitExceeded`/`rateLimitExceeded`, HTTP 429, or a full limiter queue |
| `StorageUnavailableException` | network / 5xx after retries | as above, opens breaker | reason `backendError`, HTTP 5xx, a transport failure, or an open circuit |
| `StorageNotSupportedException` | capability missing | Core takes fallback path | — |
| `StorageException` (base) | anything else | `502 ProviderError retryable=false` | any other status |

Each carries `Provider`, `ProviderStatus`, `ProviderMessage` and never includes credentials. Drive answers WHY it refused in `error.errors[].reason`, and the reason is read before the status, because one 403 is a rate limit, another a full account and a third a real permission problem; the status is only the fallback. A provider message that carries a credential — Drive does not echo one, but a proxy or a mis-set `Authorization` header can — is dropped whole, message and inner exception alike, rather than pattern-edited.

---

## 6. Transfer pipeline

### 6.1 Upload (single-shot)

```
Kestrel body (PipeReader)
   → LengthEnforcingStream (fails if bytes ≠ Content-Length)
   → HashingStream (SHA-256 + MD5 incremental)
   → adapter.PutAsync(path, stream, length)
```

Sequence in `UploadService.PutAsync`:
1. Validate path (FS §3.1); check path locks (§3.3); resolve or create parent folder nodes (`mkdir -p` in the index; provider folders are created in step 4).
2. Check overwrite policy (`If-None-Match: *`; `overwrite` flag) against the live node at `path`, if any.
3. `PlacementEngine.Choose(size, path)` → ordered candidates.
4. **Prepare** on each candidate in turn until one succeeds: create a `request` reservation; `EnsureFolderAsync(parent)`; for providers that expose a pre-flight (Drive resumable session creation with `X-Upload-Content-Length`, OneDrive `createUploadSession`) open the session now. On `StorageQuotaExceededException` / `StorageUnavailableException` here → release the reservation, apply the partition bookkeeping from FS §5.4 step 6, try the next candidate. **No fallback is attempted once step 5 has started reading the body.**
5. Stream the body via `PutAsync` (or the session from step 4) to a **temporary name** `<parent>/.psps-upload-<ulid>-<name>` — reserved prefix, so a crash never leaves a half-written object at the real path and rescan recognises it. Capacity/availability failures during the transfer → partition bookkeeping as above, delete the temp object if it exists, return `507`/`503` to the client (which retries; placement now skips the partition).
6. Verify `X-Psps-Sha256` if given; on mismatch delete the temp object, release, `422`.
7. **Same-content check**: if the live node at `path` references a blob with the same `(sha256, size)` → delete the temp object, release, update node metadata only (mtime, content type, user meta), return `200`.
8. **Overwrite**: if a different live node exists at `path` → trash it (§8.4) — `TrashService.TrashFileAsync(existing, "overwrite")`, which moves its object to `.psps-trash/<nodeId>/<name>` beside a sidecar, or promotes it to another live reference per §8.3 (a). This happens **before** the move in step 10, so the old object has already left `path`'s provider location when the new one arrives, and the previous content is safe in the trash whatever happens next. The trashed node keeps its own row, so step 10 always creates a NEW node rather than reusing the old one's id.
9. **Dedup**: if `dedup.mode == reference` and a blob with `(sha256, size)` exists whose partition is `active|readonly` → delete the temp object, release, create the node as a reference (`is_canonical = false`, `ref_count++`), return `201` (`200` if step 8 trashed a previous node).
10. `MoveAsync(temp → final path)`; tx: create blob (`holder_node_id` = new node) + node (`is_canonical = true`), `used_bytes += size`, release reservation. Return `201` (`200` if step 8 trashed a previous node).

The committer runs these checks in the order **7 → 9 → 8**, not the numbering above: the dedup decision (9) has to be made before the destination is overwritten (8), because when the destination shares its blob with the new content the overwrite is a reference removal rather than a trash, and running 8 first would drop the very reference 9 is about to reuse. The steps are otherwise independent, so the reordering changes nothing else.

Steps 8–10 happen after the bytes are safely on the provider, so the only inconsistency window is: object at a temporary name with no index row. The `upload-cleanup` job (enqueued at startup, on schedule, and by rescan) deletes `.psps-upload-*` objects older than `upload.sessionTtl` that no `uploads` row references.

**Failure analysis of the step 8 → 10 seam.** Step 8's own physical move precedes its index transaction and is compensated on failure (§8.3), so a failed trash leaves the previous node live and its object where it was, and the upload fails with nothing changed but a temp object to sweep. Once step 8 has committed, the previous content is a trash entry with its own row: if step 10's move then fails, the temp object is deleted, the reservation released, and the path is left with no live node — the client's write failed and a restore brings the previous content back. If step 10's move succeeds but its index transaction fails, the object at `path` is a brand-new orphan with no index row anywhere (the previous node's row describes a trash slot, not this location), so it is deleted — the FS §7 bullet for exactly this case. There is no longer any state in which the object and the index disagree about `path`.

Renames of the temporary object: native on LocalFs/Drive/OneDrive/Dropbox; on S3 the adapter's `MoveAsync` is `CopyObject` + `DeleteObject` up to 5 GiB and a multipart copy (`CreateMultipartUpload` + `UploadPartCopy` with 1 GiB ranges + `CompleteMultipartUpload`) above 5 GiB, so objects of any size can be renamed, trashed and promoted on S3 partitions.

### 6.2 Resumable upload (REST) and multipart (S3)

Both map to the same `UploadSessionService`:

- `Begin` → placement with the **prepare** step of §6.1 (reservation of `owner_kind = upload` if size known; `adapter.BeginUploadAsync(tempPath, size)` is the pre-flight that may trigger fallback) → persist `uploads` row with `provider_session_json` and a fresh `hash_state`.
- **Parts are always forwarded to the provider, and hashed, in strict order**, whatever the adapter's capabilities. This is what makes the full-content SHA-256/MD5 computable without an ordered copy of the object anywhere: `hash_state` (a serialisable incremental SHA-256 + MD5, own implementation in `Psps.Core.Hashing` because `IncrementalHash` cannot export state) is advanced only by forwarded parts and persisted with `next_part` in the same transaction. The `UnorderedParts` capability is kept on the interface for a later optimisation (forward immediately, hash from the buffer) but Core does not use it in v1.
- `WritePart(n, stream, len)`:
  - if `n == next_part` → `session.WritePartAsync` through a hashing stream (advances `hash_state`; per-part MD5 recorded in `upload_parts` for the S3 composite ETag), then `next_part++`, then **drain buffer**: while a buffered part `next_part` exists on disk, forward it the same way and delete the buffer file.
  - else if `n > next_part` and buffer budget allows (`Σ buffered sizes + len ≤ upload.partBufferBytes`) → write to `<dataDir>/partbuf/<uploadId>/<n>` (computing the part MD5 while writing), record `buffered`.
  - else → REST: `409 PartOutOfOrder` with `nextPart`; S3: `503 SlowDown` (clients back off and retry; rclone and the AWS SDKs do).
  - Re-upload of an already-received part number: identical size+MD5 → `200` idempotent; different → `400 InvalidPart` (S3 allows replacing parts before completion; we do not, because the earlier part may already be forwarded and hashed).
- `Complete` → verify parts 1..N are all forwarded (`409 PartOutOfOrder`/S3 `InvalidPart` otherwise) → `session.CompleteAsync` → finalise `hash_state` → verify SHA-256 if expected (`x-amz-checksum-sha256`, `X-Psps-Sha256`, or the `complete` body) → then exactly §6.1 steps 7–10 (same-content → overwrite/trash → dedup → move temp to final → commit).
- Session state is re-hydrated from `uploads` on every request (no in-memory session affinity), guarded by a per-upload `SemaphoreSlim` in a `ConcurrentDictionary` so concurrent part requests for one upload are serialised at the forward/buffer decision.
- **Rewind on resume (ADR-0017, closed in M4).** The adapter call in `WritePart` happens before, and outside, the transaction that records the part — an adapter call is never held inside a transaction. A crash in that window leaves the provider object one part longer than the row records. So every re-hydration goes through `UploadSessionService.ResumeAsync`, which calls `session.RewindAsync(bytes_received, next_part)` immediately after `adapter.ResumeUploadAsync`: the session is put back on the boundary the index recorded, the unrecorded bytes are discarded, and the client simply re-sends that one part. `RewindAsync` is idempotent when the provider already holds exactly `bytes_received` bytes, so the ordinary resume path pays nothing. Adapters implement it without re-reading the object: LocalFs `SetLength`s the file, S3 drops the recorded parts past the boundary and lets the re-sent part number overwrite (no network call), Drive/OneDrive use their committed-range query.
  **Drive (M7): probe, then skip ahead.** Drive's rewind is a `PUT <session URI>` with `Content-Length: 0` and `Content-Range: bytes */<total or *>`; the `308` answers `Range: bytes=0-<last>`, which is the provider's own word on where the object ends. Three cases, and only one of them is a failure. *Committed == recorded* — the ordinary resume, a no-op. *Committed > recorded* — the crash window itself: a chunk reached Drive and its index commit was lost. Drive's resumable protocol cannot truncate an object, so the session does the opposite of a rewind — it moves `sent` forward to the committed offset and records `skip = committed - recorded`, and the part the client re-sends has its first `skip` bytes read from the caller (Core's hashing stream must observe every byte) and then dropped instead of being forwarded a second time. The client therefore loses nothing and Drive is never asked to unsay what it has. *Committed < recorded* — Drive lost bytes the hash state already covers, which no rewind can fix: `StorageException`, `409 UploadCorrupted`, as everywhere else. A fourth answer, `200`/`201` with the file resource, means Drive had already completed the upload (the completing PUT landed, its answer did not): the session adopts the object and `CompleteAsync` reports it. A `404`/`410` on the probe or on a chunk is neither: the session URI is gone (Drive keeps one for a week), so it is `StorageSessionLostException` → `410 UploadExpired` and a torn-down row. A session carrying an outstanding `skip` refuses to complete, because those bytes are on the provider but not in the hash. The MD5/hash state is never rewound and never needs to be — the serialised session state is written in the same transaction as the part row, so the state a resume imports is exactly at `bytes_received`.
  **OneDrive (M10.5): the same window, through `nextExpectedRanges`.** Graph's rewind is a `GET <uploadUrl>`, answered with `{"nextExpectedRanges":["<committed>-"]}` — the first byte Graph still wants, which is the provider's own word on where the object ends. The three cases mean exactly what they mean on Drive: *equal* is a no-op, *more* is this crash window and sets the same `skip` (the re-sent part's first `skip` bytes are read from the caller and not forwarded again), *fewer* is `StorageException` → `409 UploadCorrupted`, and a `404`/`410` on the probe or on a fragment is `StorageSessionLostException` → `410 UploadExpired`. Two things differ, and both follow from Graph requiring the object's TOTAL in every fragment's `Content-Range`. First, an upload that cannot declare one is refused by `BeginUploadAsync` with `StorageNotSupportedException` before any request goes out — `RequiresUploadLength` already keeps such an upload out of placement (FS §5.4 step 4a), so the throw is a backstop. Second, the fragment carrying the object's last byte FINISHES it and is answered `200`/`201` with the driveItem instead of `202`: the session ADOPTS that item, carries it in the serialised state (`"item"`), and `CompleteAsync` reports it without another request. A rewind on an adopted session therefore probes nothing — a spent Graph upload URL answers `404`, where Drive's would have answered with the resource, so the adopted item is the one part of this state that cannot be re-derived. That is the ordinary path for every object whose size lands on the 320 KiB grid, not an edge case. Fragments are 10 MiB (`OneDriveLimits.FragmentSize`, a multiple of the grid; Graph's own ceiling is 60 MiB), are never retried because they carry the caller's forward-only body, and carry NO `Authorization` header — the upload URL is itself the credential and Graph refuses a request that brings a second one. A `416` on a fragment means Graph already holds those bytes; it fails the part and the next rewind reconciles the boundary.
  **Dropbox (M10.8): a zero-byte `append_v2`, reading `correct_offset`.** Dropbox has no status endpoint for an upload session, so the rewind probe is an EMPTY `files/upload_session/append_v2` at the recorded offset. Success means Dropbox holds exactly that many bytes — the ordinary resume, a no-op. A `409 incorrect_offset` carries `correct_offset`, the provider's own word on where the session ends, and the three cases are Drive's: *equal* is a no-op, *more* is this crash window and sets the same `skip` (the re-sent part's first `skip` bytes are read from the caller and not appended again), *fewer* is `StorageException` → `409 UploadCorrupted`. `not_found` (the session never existed, or expired — Dropbox keeps an idle one for 48 hours) and `closed` (already finished) are `StorageSessionLostException` → `410 UploadExpired`, on the probe, on a data append and on `finish` (where Dropbox wraps them as `lookup_failed/…`). What differs: there is no grid and no tail — an append may be any size up to 150 MiB, so a part goes out as sequential appends that are windows onto the caller's stream and nothing is carried between parts; no declared total is needed (`RequiresUploadLength` is NOT set), though one that was declared is enforced; an `incorrect_offset` on a DATA append is never guessed at — the part fails and the next resume's probe decides; and `AbortAsync` sends nothing, because Dropbox has no cancel endpoint. `finish` runs under its own, longer attempt bound (`DropboxResilienceOptions.CompleteAttemptTimeout`, 10 min — Dropbox assembles the whole object before it answers, which for a multi-gigabyte session can outlast the ordinary 100 s) and is retried; a RETRY that meets a session Dropbox has already closed — the first finish succeeded but its answer was lost — adopts the file at the commit path when it has exactly the uploaded size, instead of reporting a lost session over a good upload, looking it up at most three times with a doubling wait (10 s, 20 s) because a file Dropbox has only just committed may not be visible yet; a first attempt meeting `closed` is never adopted. Appends carry the caller's body, so they are neither retried nor under the attempt timeout; `start` and the probe have empty bodies and are both, and `finish` is retried under the completion bound above. The resumed state (`{"v":1,"sessionId","path","offset","total","mtime","nextPart","skip"}`) is validated strictly: `v == 1`, a session id, offset ≥ 0, 0 ≤ skip ≤ offset, next part ≥ 1, the accepted bytes within any declared total, and a commit `path` that lies INSIDE this partition's root, is not the root itself, has no `.`/`..` segment, and whose leaf is a Core upload temporary (`.psps-upload-…`, which every session Core opens is). That last check is resume-only: the one caller that writes elsewhere through a session — an index snapshot over 150 MiB, `psps-index-….db.gz` — does so through `PutAsync`'s own session, which never serialises.
  **Residual, on every provider (M10.8 review): a Core-driven complete checks the object's SIZE, not its provider hash value.** No in-flight provider hash survives a restart — only Core's SHA-256/MD5 `hash_state` is serialised — so a session Core drives across requests records the provider hash it is given at completion without comparing it to the bytes. Core's own SHA-256 covers every byte it forwarded, but two things are therefore caught only by a FULL scrub: the bytes a rewind SKIPPED (the provider's copy of the re-sent skip region is never compared with what the client re-sent), and corruption that happened on the provider side. The single-caller `PutAsync` path does compare, because it holds its hash in memory end to end. A possible future fix for Dropbox is to serialise `DropboxContentHash`'s block state in `provider_session_json` (it already exports and imports mid-block) and compare at finish.
  A provider object *shorter* than `bytes_received`, or a boundary the adapter cannot reach, is the case a rewind cannot fix: `RewindAsync` (or `ResumeUploadAsync` before it) throws `StorageException`, the session is torn down (temp object deleted, reservation released, buffer files and row removed) and the client gets `409 UploadCorrupted` and starts a new upload. This still fails closed — a hash is never committed over bytes it did not observe.

Part sizes: REST fixed `part_size` per session. S3 clients choose their own sizes (≥ 5 MiB). Drive resumable uploads require chunks in multiples of 256 KiB except the last: the Drive session buffers the tail remainder of each part in memory (< 256 KiB) and prepends it to the next part (the same applies to OneDrive's 320 KiB fragments). The re-cutting is `ChunkAligner` (M7): the aligned bytes go out as PUTs of at most `upload chunk size` (8 MiB) that are windows onto the caller's stream, so the tail is the only thing a Drive session ever holds — the chunk itself is never buffered. `BytesAccepted` is therefore `sent + tail - skip`: Core has hashed the tail even though Drive does not hold it yet.

**Part rules by session kind (M5).** `uploads.kind` decides which set `UploadSessionService` applies, and an S3 session records `part_size = 0` because it has none:

| | REST (`kind = "rest"`) | S3 (`kind = "s3"`) |
| --- | --- | --- |
| part number | ≥ 1; with a declared size, ≤ the last part number | 1 ≤ n ≤ 10000 |
| at write time | exactly `part_size`, except the last part; with an unknown total size a short part ends the object and nothing may follow it | ≤ 5 GiB (`EntityTooLarge`); a **short part is accepted**, because it may legitimately be the last one and S3 clients send parts out of order |
| at complete time | parts 1..N all forwarded, and `bytes_received` = the declared size when there was one | every forwarded part except the highest-numbered must be ≥ 5 MiB, else `EntityTooSmall` — and **the session is left open**, so the client can abort it or replace the offending part |

The two S3 size rules are the only place Core knows an S3 error code: `UploadSessionService` raises them as a `ValidationException` whose message begins `EntityTooLarge`/`EntityTooSmall`, and `MultipartHandlers` turns that prefix into the S3 code. Everything else about an S3 session — ordered forwarding, the buffer, the hash state, completion — is the REST path verbatim.

An S3 session additionally carries `uploads.s3_upload_id`: 24 random bytes as base64url, the opaque `uploadId` every multipart request quotes, unique among live sessions and looked up with `IUploadRepository.GetByS3UploadIdAsync`. Only S3 sessions have one, which is what makes a REST resumable upload invisible to `ListMultipartUploads` and an S3 one invisible to `GET /v1/uploads`. `x-amz-meta-*` from the `CreateMultipartUpload` is persisted in `uploads.user_meta_json` and handed to the committer at complete time, so the finished object carries the metadata the create asked for. Ownership beyond the kind is not checked: psps is single-user, so any S3 credential with the right scope may act on any S3 upload.

### 6.3 Part buffer

Directory `<dataDir>/partbuf/`. A `PartBufferService` tracks total bytes (persisted in `upload_parts` so it is correct after restart). Cleanup: on upload complete/abort, and on startup for sessions that no longer exist. Config `upload.partBufferBytes` (default 1 GiB); if the VPS disk is tiny set to 0 → strict ordering only (S3 clients then need concurrency 1). Sizing guidance: rclone's default is 4 concurrent 5 MiB parts per transfer and 4 transfers (80 MiB); the AWS CLI uses 10 × 8 MiB (80 MiB); 1 GiB comfortably covers several tools running at once with larger chunk sizes.

When the budget is full, `PartOutOfOrder(nextPart)` names the head of the gap even though later parts are safely buffered, so a REST client obeying it literally resends from there (FS §6.2, ADR-0014).

**The S3 mapping, settled in M5.** The same `PartOutOfOrderException` means two different things on the S3 surface, so it is answered in two places:

- From `UploadPart` it is `503 SlowDown` with `Retry-After: 1` — the default in `S3ErrorMapper`. S3 has no way to say "send part 3 first", and `SlowDown` is the one code every client already backs off and retries on; `nextPart` is deliberately not leaked, because an S3 client has nowhere to put it. A client that keeps its parts in flight will eventually send the one the session is waiting for, and with `upload.partBufferBytes = 0` a single-threaded client (`--s3-upload-concurrency 1`, `ConcurrentServiceRequests = 1`) never sees it at all.
- From `CompleteMultipartUpload` it is `400 InvalidPart`, thrown by `MultipartHandlers` around its `CompleteAsync` call: at complete time the exception means a part the client listed never landed, which is exactly what `InvalidPart` tells it. The handler checks the client's part list against the session first — strictly ascending numbers (`InvalidPartOrder`), exactly 1..N with no gaps and every ETag equal to the recorded `upload_parts.md5` (`InvalidPart`) — so most mismatches are refused before any bytes are assembled and the session survives to be retried or aborted.

### 6.4 Download

`DownloadService.OpenAsync(node, range)` → resolves blob → checks partition state (`disabled`/`unreachable` → `503`) → `adapter.OpenReadAsync(ref, range)` → the endpoint copies the stream to the response with `CopyToAsync` using an 80 KiB buffer, honouring cancellation. Content headers come from the index, not the provider (one round-trip fewer). `Content-Length` for ranges is computed from the index size. If the provider returns fewer bytes than expected, the response is aborted (not silently truncated) and the blob is flagged `size-mismatch`.

### 6.5 Bandwidth and concurrency limits

Per-partition semaphore (§5.3) applies to transfers as well. A global `TransferGovernor` enforces `jobs.maxBytesPerSecond` for job traffic only (token bucket), never for interactive requests.

---

## 7. Adapters

### 7.1 LocalFs

Config: `{ "path": "/mnt/vol1", "capacityBytes"?: n }`. Root = `path/ps-ps/`. Capabilities: `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | PreservesMtime | CaseSensitive`. Quota: `capacityBytes` if set else `DriveInfo.AvailableFreeSpace + used`. `ProviderRef` = relative path. Uploads write to the temp name then `File.Move` (atomic on same filesystem). Resumable session = append to the temp file; `Serialize` = path + bytes written. Used for all integration tests.

On a host filesystem this adapter did NOT mark `CaseSensitive` for (a Windows or default macOS volume), `StatAsync` still has to report the spelling actually stored, not the one asked for (§5) — but `File.Exists`/`Directory.Exists` match case-insensitively without saying which spelling matched. `ResolveStoredSpelling` therefore enumerates the WHOLE parent directory and compares each entry's name ordinally, case-insensitively: **O(entries in the parent folder) per `StatAsync`**, not O(1), on such a host. A no-op on a case-sensitive one (Linux, most CI), where the requested spelling is already the only one that can exist and no enumeration runs. This is the cost `UploadPreparer`'s case-only-sibling guard (§7.5) buys on a case-insensitive partition, same as the equivalent read every OAuth adapter already pays for the same reason.

### 7.2 S3-compatible

Config: `{ "endpoint": "https://<acct>.r2.cloudflarestorage.com", "region": "auto", "bucket": "…", "accessKeyId": "…", "secretAccessKey": "…", "forcePathStyle": true, "capacityBytes": n, "storageClass"?: "STANDARD" }`. `capacityBytes` REQUIRED (buckets report no quota). Root = key prefix `ps-ps/`. Capabilities: `ServerSideCopy | ServerSideMove(copy+delete) | RangeRead | ProviderMd5 (single-part ETag only) | CaseSensitive`. Deliberately NOT `UnorderedParts`: S3 multipart accepts parts in any order, but Core's part buffer reorders for every adapter (ADR-0014) and the running whole-object MD5 of §6.2 is only defined in order, so the session's `SupportsUnorderedParts = false` is the authoritative answer. Uses `AWSSDK.S3` with `AmazonS3Config { ServiceURL, ForcePathStyle, AuthenticationRegion }`. Set `RequestChecksumCalculation = WHEN_REQUIRED` and `ResponseChecksumValidation = WHEN_REQUIRED` for every endpoint: recent SDK versions default to adding CRC-based checksums that some third-party endpoints (notably Backblaze B2 and older MinIO) reject. R2 and AWS accept either setting. `ProviderRef` = `{ "key": "…" }`. Multipart via `InitiateMultipartUpload`/`UploadPart`/`CompleteMultipartUpload`; session state = uploadId + key + part etags. `MoveAsync`/`CopyAsync` use `CopyObject` up to 5 GiB and `UploadPartCopy`-based multipart copy above (§6.1); `PutAsync` switches to multipart internally when `length` > 5 GiB (the `PutObject` limit). Stat uses `HeadObject`. Provider hash for scrub: the object's ETag — MD5 for single-request puts (`provider_hash_kind = md5`) or the composite ETag recorded at completion for multipart objects (`composite-etag`); both are stable as long as the object is not rewritten by another tool. `CopyAsync`/`MoveAsync` return a `TransferResult` carrying the destination's own ETag, classified the same way `StatAsync` classifies a `HeadObject`'s: a `CopyObject` rewrites the object as a single part (`md5`), a multipart copy produces a new composite (`composite-etag`), and an ETag of any other shape reports no hash at all. It falls out of the copy's own response — never an extra `HeadObject` — and Core writes it to `blobs.provider_hash`/`provider_hash_kind` in the same index transaction that repoints `provider_ref`. `ListAsync` uses `ListObjectsV2` with `Prefix`/`Delimiter`, merging `CommonPrefixes` and `S3Objects` into one ordinal-sorted sequence per page and hiding the folder markers of ADR-0018 as entries. `EnsureFolderAsync`/`DeleteFolderIfEmptyAsync` write and remove those markers. `CheckHealthAsync` = one `ListObjectsV2` under the root prefix with **no retry**, and its exception policy is the same as Drive's (§7.3): a `StorageAuthException` **propagates** and every other `StorageException` becomes `HealthResult(Ok: false, Error)` — `HealthService` records a returned failure with `authFailure: false` and needs three consecutive ones, while a thrown one records `authFailure: true` and flips the partition to `unreachable` on the first failed sweep (FS §4.3), which is what revoked or rotated keys must do since no later sample can fix them.

Tested against MinIO (Testcontainers) in CI; documented and live-tested against R2, AWS, B2.

### 7.3 Google Drive

Config: `{ "clientId"?, "clientSecret"? (fall back to server-wide), "refreshToken": "…", "rootFolderId"?: "…", "accountEmail": "…" }`. Root = folder `ps-ps` under My Drive (id cached). Capabilities: `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | ProviderMd5 | PreservesMtime` (Drive stores `modifiedTime` settable on create/update). Not case-sensitive-safe: Drive allows duplicate names in one folder; the adapter treats the *oldest* file with a given name as the object and reports others as import conflicts during rescan.

- Auth: `GoogleAuthorizationCodeFlow` with scope `https://www.googleapis.com/auth/drive` (full Drive scope is needed to read/rescan content created outside ps-ps; `drive.file` would only see files the app created — document this in the CLI help). OAuth flow: the CLI starts a loopback listener on `127.0.0.1:<random>` and opens the browser; the server-side `reauth` variant returns the auth URL and the CLI relays the code. Refresh tokens are stored encrypted. Your own OAuth client in a Google Cloud project is required (`providers.gdrive.clientId/Secret`); "testing" mode apps have 7-day refresh tokens, so the docs tell the user to publish the app (internal/external) to get non-expiring tokens.
- Folder resolution: `ProviderPath` → walk segments with cached `files.list q="'<parent>' in parents and name='<seg>' and mimeType='application/vnd.google-apps.folder' and trashed=false"`. Create on miss under a per-path lock.
- Upload: single-shot ≤ 5 MiB via `multipart` upload; otherwise **resumable** (`files.create` with `uploadType=resumable`), chunks multiple of 256 KiB; the `IUploadSession` wraps the resumable session URI (`Serialize` = URI + bytes sent + tail buffer base64). Resume uses a `Content-Range: bytes */<total or *>` probe to learn the server's committed offset, and skips ahead over anything the provider already holds (§6.2). State JSON: `{"v":1,"uri","path","sent","tail"(base64),"total","contentType","mtime","nextPart","skip"}`. The session URI — the initiate's `Location`, resolved against the initiate endpoint when relative — must be absolute HTTPS, the same rule as OneDrive's upload URL (`GraphJson.IsUploadUrl`): a `Location` that fails it is `StorageUnavailableException` at begin, and a persisted state whose `uri` fails it is `StorageSessionLostException` on resume (a missing `uri` stays corruption, `409 UploadCorrupted`). Completion is one last PUT carrying the tail and, for the first time, the real total (`bytes */<total>` when the tail is empty — which is also how a zero-byte upload finishes). **Chunk PUTs never quote the total**, not even the one carrying the object's last byte: quoting it would finish the object mid-part, and Core's completion is a separate request one re-hydration later (§6.2), which would then meet a session URI Drive had already spent — a correct upload reported as `409 UploadCorrupted`. For the same reason a probe answered `200`/`201` with the resource is *adopted*, not treated as corruption: it is the far end of the ADR-0017 window, where the completing PUT landed and its answer was lost, and `CompleteAsync` then reports that resource without a second request. Chunk PUTs are never retried (they carry the caller's forward-only body); the initiate, the probe and the abort `DELETE` are.
- Quota: `about.get(fields=storageQuota)` → `limit`, `usage`. `ProviderRef` = `{ "id": "…" }`. Move = `files.update` with `addParents/removeParents` + `name`. Delete = `files.delete` (permanent; ps-ps' own trash is used, not Drive's, to keep semantics uniform).
- Rate limits: ~12 000 queries/min/user shared across all partitions using the same OAuth client → global limiter per client id in addition to per-partition.
- Hash: `md5Checksum` from `files.get(fields=md5Checksum)`; Drive also returns `sha256Checksum` (since 2023) → `ProviderSha256` capability set when present.

**Server-mediated OAuth.** The authorisation-code flow is provider-neutral and lives in Core, not in any adapter: `IOAuthFlow` (`ProviderKind`, `RequiresClientSecret` (default `true`), `Start(client, redirectUri, state)`, `ExchangeCodeAsync(client, redirectUri, code, flowState, ct)`) is exposed by `IStorageAdapterFactory.OAuth`, null for providers that have none. Both halves run on the SERVER (ADR-0020) — it holds the OAuth client secret, where there is one, and calls the token endpoint — so the CLI only opens a loopback listener, sends the user to the consent URL and relays the code back. `OAuthStateStore` holds the pending flows in process memory keyed by `state` (32 random bytes, base64url, single use, ten-minute TTL): persisting them would put a client secret in the index for a value that lives for minutes, and ps-ps is one process (ADR-0004). `OAuthClientResolver` picks the client — the partition config's `clientId`/`clientSecret` first, then `providers.<kind>.*`; a missing client id is always a `ValidationException` naming the setting key, and a missing secret is one too **only when the flow's `RequiresClientSecret` says it needs one** (`OAuthClientCredentials.ClientSecret` is nullable). `PartitionService.AddWithOAuthAsync` ends in the ordinary `AddAsync` path with `refreshToken` filled in, so the health probe, the root folder and the quota read still decide whether a grant becomes a partition; `CompleteReauthAsync` rewrites only `config.refreshToken` (re-encrypted), moves `updated_at` so the adapter registry rebuilds the adapter, and runs a health check. A `StorageAuthException` raised by `ExchangeCodeAsync` — and only by it — becomes a `ValidationException` in `PartitionService`, so a refused authorisation code answers `400 Validation` rather than the 502 a provider failure gets: it is the caller's request being wrong, not an outage. An auth failure *after* the exchange (the add-time health probe refused for want of a scope, an app the account's admin revoked) keeps its own type and its 502: the code was accepted, and re-running the flow would change nothing.

**PKCE for public OAuth clients (ADR-0022).** OneDrive and Dropbox register only a public application identifier with a desktop app — no client secret — and authenticate the code exchange with PKCE (RFC 7636) instead: `PkceChallenge.Create()` (`Psps.Core.Auth`) mints a 32-byte, base64url `code_verifier` and its S256 `code_challenge`; a public-client `IOAuthFlow.Start` puts the challenge and `code_challenge_method=S256` on the consent URL and returns the verifier as `OAuthStart.FlowState`. `FlowState` is opaque to Core and MUST NEVER leave the server: `OAuthStateStore.AttachFlowState` files it against the pending flow (keyed by `state`, alongside the client credentials) immediately after `Start` returns, and `PartitionService.BeginOAuthAsync`/`BeginReauthAsync` hand back `start with { FlowState = null }` — the REST DTO (`OAuthStartJson`) has no field for it at all. The exchange reads it back off the pending flow and passes it into `ExchangeCodeAsync`'s `flowState` parameter, where a public-client flow sends it as `code_verifier`; Drive's flow, which needs none, ignores it. `RefreshTokenSource` (`Psps.Core.Auth`) is the RFC 6749 §6 refresh-token → access-token dance both new adapters build their client on: `HttpClient` and `System.Text.Json` only, no provider SDK. It caches the access token until 60 s before its `expires_in`, serialises concurrent refreshes behind one `SemaphoreSlim` so a burst of callers triggers exactly one token request, exposes `Invalidate()` for a provider that answers 401 on a token it still considers good, and hands every refusal to an adapter-supplied `Func<Exception, string, StorageException>` so the same mapper that scrubs every other provider failure decides what a token refusal means (an `invalid_grant` is marked permanent the way `GoogleDriveErrors.PermanentAuthKey` already marks Drive's). A rotated `refresh_token` in the response replaces the one held in memory for later refreshes and is handed to the source's `onRotated` callback, which writes it back into the partition's encrypted config (§9.1, ADR-0026).

**Drive operation mapping.** The adapter's calls, one per contract method. `CheckHealthAsync` = `about.get(fields=storageQuota,user)` with **no retry** — health is a cadence-driven sample, not a request a user waits on, and against a dead account a retry ladder's backoff would dominate the check while telling us nothing the next sample would not; the circuit breaker still observes it. The probe's exception policy is deliberate: a `StorageAuthException` **propagates** and every other `StorageException` becomes `HealthResult(Ok: false, Error)`. `HealthService` records a returned failure with `authFailure: false` and needs three consecutive ones to mark the partition unreachable, while a thrown `StorageAuthException` records `authFailure: true` and flips it on the first failed sweep — which is what a revoked or expired grant must do (FS §4.3, FS §20 scenario 11), since no later sample can fix it and the cure is `partition reauth`. `GetQuotaAsync` = `about.get(fields=storageQuota)` → `limit`/`usage`, both nullable (an unlimited account reports no `limit`). `StatAsync(path)` resolves the parent folder id from the cache and runs `files.list` for the name over files and folders with `trashed = false` and `fields=files(id,name,mimeType,size,modifiedTime,md5Checksum,sha256Checksum,createdTime)`, and reports the returned `ObjectInfo.Path` under the file's own `name` field rather than the segment asked for (DS §5) — the same rule LocalFs and every other adapter follow, so `UploadPreparer`'s case-only-sibling guard (§7.5) has something to compare against no matter which adapter it is running over. Drive does NOT set `CaseSensitive` (M10.3), so the guard is wired up for it; whether it can ever actually FIRE on Drive depends on whether `files.list q="name = '…'"` matches case-insensitively, which is a live-account question no unit or contract test here can settle (`Psps.Adapters.Live` has no case-collision fact). Until a live run answers it, the guard is either doing real work or costing one harmless extra `files.list` per upload. `ListAsync(prefix, recursive)` pages the folder's children with `pageSize=1000` + `nextPageToken`, sorts each folder ordinal **in memory** (Drive's `orderBy=name` is a locale-aware collation that puts `B` before `a`, which would make a rescan report phantom moves), and walks subfolders depth-first when asked. `OpenReadAsync(ref, range)` = `GET files/{id}?alt=media` through the authenticated `HttpClient` with a `Range` header, the response stream wrapped so disposing it releases the response. `PutAsync` ≤ 5 MiB = one `uploadType=multipart` POST (metadata part: `name`, `parents`, `modifiedTime`, `mimeType`; media part streamed and hashed in flight, and Drive's returned `md5Checksum` checked against it); above 5 MiB the resumable protocol is driven to completion internally. `CopyAsync` = `files.copy` carrying the source's `modifiedTime` over, because Drive stamps a copy with the time it was made. `DeleteAsync(ref)` = `files.delete` (404 → success). `EnsureFolderAsync` = the folder cache's resolve-with-create; a level whose by-name lookup finds only folders spelled differently from the requested segment (ordinal, NFC) is refused with a `StorageConflictException` and nothing is created, and among several matches an exact spelling wins over an older case variant (ADR-0025; the partition root's own name is taken as found). A read (`createMissing: false`) that finds only a case variant answers "absent" and caches nothing. `DeleteFolderIfEmptyAsync` = `files.list(parents, pageSize=1)`; empty → `files.delete(folderId)` → invalidate the cached subtree. Four rulings shape the rest:

- **Move is delete-then-update, not an atomic overwrite** (ADR-0021; the delete is named in FS §7's closed list). `MoveAsync(ref, to)` = `files.update(id, addParents=<newParent>, removeParents=<oldParent>, name=<newName>)` — but Drive has no rename-over: an update onto an occupied name happily leaves a *second* file with that name in the folder, and the oldest-wins rule below would then keep answering with the object that was supposed to be replaced. So the destination is listed, every FILE occupant carrying EXACTLY the destination name (ordinal, NFC) is deleted, and the update follows. An occupant whose name differs only by case refuses the move or the copy with a `StorageConflictException` and nothing is deleted (§7.5's case rule); the object being moved is skipped before that check, so a case-only rename of a file is Drive's plain rename. A same-named **folder** is never cleared — `files.delete` of a Drive folder permanently deletes its whole subtree, which is far beyond the name collision ADR-0021 authorises — so a folder at the destination refuses the move or the copy with a `StorageException` (naming the conflict, never the path or a token) and nothing is deleted at all, not even the files beside it. The window between the two steps is the price of the provider's model; a crash inside it leaves the destination missing rather than wrong, which is the failure Core can recover from. `CopyAsync` clears the destination the same way, except that a copy whose destination is held by its own source — the exact name in the same folder — is refused with a `StorageConflictException` before anything is deleted (clearing it would delete the file being copied), the refusal OneDrive and Dropbox already made.
- **Duplicates: the oldest `createdTime` wins, and nothing else is touched.** Drive allows two children of one folder to share a name and ps-ps' tree does not, so wherever a name has to identify an object — stat, listing, folder resolution — the oldest is the object and the rest are skipped. They are never deleted: the list of code paths allowed to delete a provider object is closed (FS §7), and a rescan is where a duplicate is reported as an import conflict. The id is the tie-break when two were created in the same millisecond, so the choice is stable across calls.
- **User metadata is not persisted on Drive.** `PutOptions.UserMeta` is dropped: Drive's `appProperties` cap a key and its value at 124 bytes *together* and the whole map at 30 entries, so a round trip would silently truncate metadata the index already holds losslessly. The index is the truth for user metadata. `ContentType` and `Mtime` ARE stored, because Drive owns those — and an explicit `mimeType` is always sent (`application/octet-stream` when the caller named none), or Drive sniffs the name and can decide a `.csv` is a Google Sheet, which is not a file ps-ps could read back byte-for-byte (ADR-0002).
- **`ProviderSha256` is not among the capabilities.** The flag is a promise about every object on the partition, and Drive fills `sha256Checksum` only for content it has finished hashing — a file another tool uploaded may have none. The value is still recorded per object when it is there (`ObjectInfo.Sha256`); the partition's `provider_hash_kind` stays `md5`, which Drive always has (ADR-0016).

**Drive limiter numbers.** Two limiters, in this order: a **token bucket per OAuth client id** — 50 permits/s, burst 100, queue 256 — held in a process-wide registry (`GoogleDriveRateLimiters`, a `PspsServer` singleton) so that every partition configured with the same client shares one allowance, because Google's ~12 000 queries/min quota is per *user* and a bucket per partition would let n partitions spend n times it. ≈ 3 000 requests a minute per client leaves headroom even when several ps-ps instances share the OAuth client. Then a **per-partition concurrency limiter** of 4 with a queue of 64. The client bucket's queue is deliberately four times the partition one: it is shared, so one partition's burst has to wait rather than fail the others. Retry sits outside both (6 attempts, 500 ms → 60 s, jittered); the breaker (5 failures / 60 s) sits inside. Overflow of either queue is local backpressure, not a provider failure: `StorageRateLimitedException` ("Google Drive request queue is full"), retryable for the caller and never retried inside the adapter.

### 7.4 OneDrive (Microsoft Graph)

Config: `{ "clientId"?, "clientSecret"?, "refreshToken", "driveId"?, "driveType"?, "accountEmail"?, "tenant"? }`. `clientId` falls back to `providers.onedrive.clientId`; `clientSecret` has no server-wide fallback and is normally ABSENT, because the desktop application ps-ps registers is a public client authenticating the code exchange with PKCE (ADR-0022); `tenant` defaults to `common`. Scopes `Files.ReadWrite.All offline_access User.Read`. Root `/ps-ps` under the drive root (it may be nested — Graph addresses by path, so `team/ps-ps` costs nothing extra). Capabilities: `ServerSideMove | ServerSideCopy(async) | ReportsQuota | RangeRead | PreservesMtime (fileSystemInfo.lastModifiedDateTime) | RequiresUploadLength` plus ONE of `ProviderQuickXor`/`ProviderSha256` (see the drive-probe ruling). Upload: ≤ 4 MiB simple `PUT /content`; else `createUploadSession` with fragments in multiples of 320 KiB (same tail-buffer trick as Drive) — session URL is the serialised state. Every fragment's `Content-Range` MUST carry the total length, which Graph requires up front (`createUploadSession`'s body), so `RequiresUploadLength` is set: an upload whose size is unknown (an S3 multipart upload in particular, FS §5.5) is filtered out of placement before it ever reaches this adapter (FS §5.4 step 4a) rather than failing here. Quota: `GET {DriveRoot}` → `quota.total/used`. Copy is asynchronous in Graph (monitor URL) — poll until complete. Graph throttling: honour `Retry-After`. OneDrive is case-insensitive like Dropbox (§7.5): `CaseSensitive` not set, and the same `UploadPreparer` guard applies — so every `ObjectInfo` the adapter builds carries the PROVIDER's own `name` **in its leaf segment**, NFC-normalised before it becomes a `ProviderPath` (§5, ADR-0015). The ancestors keep the caller's spelling, which is what the guard needs and all it compares: widening it would cost a `parentReference` read per object to fix a difference nothing reads. **Ruling (M10.4): hand-written `HttpClient` calls, no `Microsoft.Graph` SDK.** The adapter speaks about a dozen endpoints, its upload bodies are forward-only streams whose retry policy it must own itself (§5.3), and the generated client would add a second retry loop against a quota the pipeline is already rationing — the same reason Drive switches the Google library's retries off and S3 switches the AWS SDK's off. It also adds no package to `Directory.Packages.props`.

**The drive probe, and why the hash kind follows the drive (M10.4 ruling).** `OneDriveAdapterFactory.CreateAsync` reads the drive document once — `GET {DriveRoot}?$select=id,driveType,quota,owner` — before it builds the adapter, and the partition's provider-hash capability follows `driveType`: `business`/`documentLibrary` → `ProviderQuickXor`, `personal` → `ProviderSha256`. Which checksum Graph fills depends on the DRIVE, not on the object (personal drives report `sha1Hash`/`sha256Hash`, business drives `quickXorHash`), and a capability is a promise about every object on the partition (ADR-0016) — §7.6 named only QuickXor, and this widens it. A config that already names BOTH `driveId` and `driveType` has said everything the probe would have learnt, so no probe is made. A probe that fails fails the BUILD with the mapped `StorageException`, not the first operation: a partition that cannot say which hash it speaks must never reach placement pretending it can. A drive whose `driveType` is unrecognised advertises NEITHER hash flag and records no provider hash — better no promise than a wrong one.

**OneDrive operation mapping.** `ProviderRef` is `{"id":"…"}`; Graph ids survive a move, and every endpoint that takes a path takes an id too, so there is **no folder-id cache** — the one piece of the Drive adapter that does not carry over. Paths use Graph path addressing (`/root:/ps-ps/a/b.txt`, with the closing colon before a sub-resource: `/root:/ps-ps/a/b.txt:/content`); `DriveRoot` is `/me/drive`, or `/drives/{driveId}` when the partition named one. Ids go into a URL with `!` left unescaped and everything else percent-encoded, because Graph's own drive ids (`b!…`) and item ids (`01ABC…!123`) carry one and a percent-encoded sub-delimiter is not guaranteed equivalent (RFC 3986 §2.2).

| Method | Graph call |
|---|---|
| `CheckHealthAsync` | `GET {DriveRoot}?$select=id,driveType,quota,owner`, **no retry** — the only drive read that does not, because health is a cadence-driven sample rather than a request a user waits on; `StorageAuthException` propagates, every other `StorageException` → `HealthResult(false, error)` (the Drive/S3 rule, FS §4.3) |
| `GetQuotaAsync` | the same call, but **with retry** → `quota.total`, `quota.used` (both nullable; an unlimited drive reports neither). The health probe is the ONLY drive read that does not retry: a quota read is on the `partition add` path and in placement, where a caller is waiting on the answer and a transient `503` must be ridden out rather than turned into a failed add. Drive's `GetQuotaAsync` retries for the same reason. The factory's drive probe retries too, and for the same reason. The breaker observes all three |
| `StatAsync` | `GET {ItemByPath}?$select=id,name,size,lastModifiedDateTime,fileSystemInfo,file,folder,eTag` → `ObjectInfo` carrying the provider's own `name`; `fileSystemInfo.lastModifiedDateTime` is preferred over `lastModifiedDateTime` (the first is the time ps-ps set, the second is when the service last touched the item); 404 → null |
| `ListAsync` | `GET {ItemByPath}:/children?$top=200&$select=…` paged by `@odata.nextLink`, sorted ordinal **in memory** per folder (Graph promises no order at all for `children`, and the orders it offers are locale-aware collations that put `B` before `a`), recursive = depth-first. A folder that is not there, or one that vanishes mid-walk, yields nothing rather than throwing |
| `OpenReadAsync` | `GET {ItemById}/content` with `Range`, **auto-redirect off** (the named `HttpClient` `psps.onedrive`): the `302`'s `Location` is fetched with a bare request carrying the same `Range` and **no** `Authorization` header, because the pre-authenticated download URL refuses one. Both responses are released when the returned stream is disposed |
| `PutAsync` ≤ 4 MiB | `PUT {ItemByPath}:/content?@microsoft.graph.conflictBehavior=replace`, body = the caller's stream through the hashing `OneDriveBodyStream`; the response is the driveItem, whose `file.hashes` gives the provider hash, checked against the in-flight hash OF THE SAME KIND when the drive reports one. Graph's simple upload carries no metadata, so `PutOptions.Mtime` — the one thing `PreservesMtime` promises — is stamped by a following `PATCH {ItemById} {fileSystemInfo:{lastModifiedDateTime}}`, and only when the caller named one. `PutOptions.UserMeta` is not persisted, for §7.3's reason: the index holds it losslessly and a provider property bag does not |
| `PutAsync` > 4 MiB | one internally-driven `OneDriveUploadSession` (M10.5): `createUploadSession`, the caller's whole stream as a single part re-cut onto the 320 KiB grid, and a completion that for a grid-aligned object IS the last fragment. The drive's own checksum is taken in flight and checked against `file.hashes`, as the simple put does; any failure aborts the session on `CancellationToken.None` and rethrows |
| `MoveAsync` | `PATCH {ItemById}` `{parentReference:{path:"/drive/root:/…", driveId?}, name, "@microsoft.graph.conflictBehavior":"fail"}` — never `replace`, because Graph matches names case-insensitively and a server-side replace could overwrite a different object whose name differs only by case without the adapter ever seeing it. A conflict (`nameAlreadyExists`) → stat the destination and judge the occupant (below): a FILE carrying exactly the name is deleted and the PATCH tried once more; the moved item itself under exactly the name means a pipeline-retried PATCH met its own earlier success, and the move is reported done — judged on both attempts, and the name is never cleared twice (Dropbox's retry-trap rule, §7.5); a case-only occupant or a FOLDER refuses the move. Nothing occupying the name → the conflict is the provider's and surfaces unchanged. The result reports NO hash: a move preserves the object, so the caller keeps the hash it had (ADR-0016) |
| `CopyAsync` | destination cleared FIRST (same rule, proactively — a collision would otherwise surface minutes later as a failed monitor), then `POST {ItemById}/copy` `{parentReference, name, "@microsoft.graph.conflictBehavior":"fail"}` (a name taken in between is never overwritten server-side) → `202` + `Location` monitor URL; poll it unauthenticated every `CopyPollInterval` up to `CopyPollAttempts` until `status: completed` → `resourceId`; `failed` → `StorageException`; a transient failure OF THE MONITOR costs an attempt rather than the operation, because the copy is still running at the provider; exhausting the attempts → `StorageUnavailableException` |
| `DeleteAsync` | `DELETE {ItemById}`; 404 → success (OneDrive's own recycle bin keeps a copy — documented, not relied on; ps-ps keeps its own trash so the semantics are uniform) |
| `EnsureFolderAsync` | walk the levels from the partition root down: `POST {parent}:/children` `{name, folder:{}, "@microsoft.graph.conflictBehavior":"fail"}`, and a `409 nameAlreadyExists` is SUCCESS — Graph serialises the race itself — but only when the existing item, statted, carries EXACTLY the requested name (ordinal, NFC); a case-only match below the partition root is a `StorageConflictException` and nothing below it is created (ADR-0025). The adapter additionally remembers the levels it has made, behind a `KeyedAsyncLock` per path, so sixteen uploads racing into one new folder issue one create per level between them rather than sixteen; that is request count, not correctness |
| `DeleteFolderIfEmptyAsync` | `GET {ItemByPath}:/children?$top=1`; empty → `DELETE {ItemByPath}`; never throws (§5.2) |

**Destination clearing (ADR-0021, FS §7).** A FILE already carrying EXACTLY the destination name is content the caller asked to replace, so it is deleted and the transfer proceeds; an occupant whose name differs only by case is refused, never deleted (§7.5's case rule), and so is a copy aimed at its own source. A **folder** is never cleared: deleting one on Graph takes its whole subtree with it, which is far beyond the name collision ADR-0021 authorises, so the move or copy is refused with a `StorageException` that names neither the path nor a token, and nothing is deleted at all.

**`POST …/copy` is retried, and is NOT idempotent — but safely.** `StartCopyAsync` sends the initiating POST through the pipeline with `retry: true`: its body is a small JSON document the factory can rebuild, unlike a fragment's stream. If the FIRST attempt actually reached Graph and started the copy but its `202`/monitor URL was lost in transit (a dropped connection, a timeout), a retried POST — still `conflictBehavior: fail` — meets a destination that already exists (or is already being written by the first copy) and answers `nameAlreadyExists`, which surfaces to the caller as a plain `StorageConflictException` rather than a second success. Nothing is LOST: the original copy still ran (or is still running) at the provider: the caller sees a conflict rather than the copy silently duplicating or corrupting the destination, and a caller who reacts to the conflict by re-checking the destination finds the copy already there. This is the same shape as Dropbox's `move_v2`/`copy_v2` retry trap (§7.5), minus the occupant-id reconciliation: Graph's `conflictBehavior: fail` alone is what keeps a retried copy from overwriting anything.

**OneDrive limiter numbers.** One per-partition concurrency limiter of 4 with a queue of 64, a breaker of 5 failures / 60 s inside it, and retry outside both (6 attempts, 500 ms → 60 s jittered). There is NO shared bucket as there is for Drive: Graph throttles per application and per drive and **says so in the response**, so the adapter prefers the `Retry-After` a throttled answer carries over any ladder it could invent. `OneDriveErrors` parks that wait in `Exception.Data[OneDriveErrors.RetryAfterKey]` (seconds or an HTTP date, both read) and `OneDrivePipeline`'s Polly `DelayGenerator` uses it in place of the next rung, **capped at `MaxDelay`** — a provider, or a proxy in front of one, asking for an hour must not hold one operation for an hour. Overflow of the queue is local backpressure, not a provider failure: `StorageRateLimitedException` ("OneDrive request queue is full"), retryable for the caller and never retried inside the adapter. `HttpClient.Timeout` is off on the `psps.onedrive` client and each attempt is bounded by `OneDriveResilienceOptions.AttemptTimeout` instead — the rule is the one §7.5 spells out for both adapters.

**Error mapping (§5.4).** Graph says WHY it refused in `error.code`, and the code is consulted before the status. `itemNotFound`/404 → `StorageNotFoundException`; `nameAlreadyExists`/409/412 → `StorageConflictException`, and so does `resourceLocked`/423 (the item exists and another writer holds it — a conflict the caller may resolve, not an outage to climb a ladder against); `insufficientQuota`/`quotaLimitReached`/507 → `StorageQuotaExceededException`; `unauthenticated`/`invalidAuthenticationToken`/401, `accessDenied`/403 and any token-endpoint refusal → `StorageAuthException`, with `invalid_grant` marked permanent in `Exception.Data[OneDriveErrors.PermanentAuthKey]`; `activityLimitReached`/429 → `StorageRateLimitedException`; `serviceNotAvailable`/5xx and transport failures → `StorageUnavailableException`; 404/410 **on an upload-session URL** → `StorageSessionLostException`; a 2xx whose body is not JSON → a plain `StorageException` (the request happened and the answer was unusable; a second attempt would send nothing different). A provider message carrying a credential marker (`Bearer `, `Authorization`, `access_token`, `refresh_token`, `client_secret`, `code_verifier`, or a JWT's `eyJ`) is dropped WHOLE, and the underlying exception is not kept as the inner one — `ToString()` is what a logger writes. **Bounded error bodies (M11.4):** an error response is read at most `OneDriveResilienceOptions.MaxErrorBodyBytes` (default 64 KiB) before it is mapped — an error body is never the caller's own content, but a misbehaving proxy or gateway can still answer with megabytes of HTML, and mapping a failure must not buffer all of it. What fits still parses as Graph's JSON and maps by `error.code`; a body cut mid-document fails to parse and falls back to mapping by STATUS alone, exactly as a body that was never JSON does.

### 7.5 Dropbox

Config: `{ "appKey"?, "appSecret"?, "refreshToken", "accountEmail"? }`. `appKey` falls back to `providers.dropbox.appKey`; `appSecret` has no server-wide fallback and is normally ABSENT, because ps-ps authorises with PKCE and a desktop install never holds the app's secret (ADR-0022) — it is accepted per partition for an app set up as a confidential client. Token endpoint `https://api.dropboxapi.com/oauth2/token` (the same for every account). Root `/ps-ps` (it may be nested; a root segment Dropbox would refuse is refused at build time). Capabilities: `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | ProviderDropboxHash | PreservesMtime (client_modified)` — no `CaseSensitive`, no `UnorderedParts`, and **no** `RequiresUploadLength`: an upload session needs no declared total, so an S3 multipart upload can be placed here. Upload: ≤ 150 MiB `files/upload`; else `files/upload_session/start|append_v2|finish` (appends ≤ 150 MiB, strictly sequential, offset in state — the session is §6.2's Dropbox paragraph). Quota: `users/get_space_usage`. Dropbox is case-insensitive: `CaseSensitive` not set; Core rejects creating a name that differs only by case from an existing sibling **on that partition's provider** (checked via `StatAsync` on every path segment before put) and reports `409`; a move, copy or folder move onto such a name is refused from the index before the provider is touched (ADR-0025). **Ruling (M10.7): hand-written `HttpClient` calls, no `Dropbox.Api` SDK**, for the reasons §7.4 gives for Graph; no package is added.

**Refs, paths and the argument header (M10.7 rulings).** `ProviderRef` is `{"id":"id:AAAA…"}`: a Dropbox file id survives moves and renames, and every endpoint that takes a `path` also takes an `id:` string. Only an `id:` string is accepted back from a ref — Dropbox reads the same argument as a PATH when it starts with `/`, so a tampered or foreign ref must never address something the adapter did not choose. Paths are Dropbox's own spelling: the account root is `""` and everything else `/`-rooted (`/ps-ps/a/b.txt`). A name ending in a space or a period is refused by the adapter before any request (Dropbox refuses them; the message names the rule, never the name), so a stat of such a path throws rather than answering null, and placement treats the partition as unable to take it. An RPC call (`https://api.dropboxapi.com/2/…`) carries its JSON argument as the body — a no-argument call sends the JSON literal `null`. A content call (`https://content.dropboxapi.com/2/…`) carries it in the **`Dropbox-API-Arg` header**, which must be pure ASCII: every character outside printable ASCII (`0x20`–`0x7E`, so DEL and every non-ASCII character) is written as `\uXXXX`, a character beyond the BMP as its surrogate pair — still valid JSON, parsing back to exactly the path meant. A download sends no body and therefore no `Content-Type` (Dropbox refuses one there). The named `HttpClient` `psps.dropbox` has automatic redirects off: Dropbox never redirects, and one that arrived must be an error rather than a hop the bearer token rides along on. A `401` on a replayable request — an RPC call (its JSON body is rebuilt) or a download (no body) — invalidates the cached access token and replays exactly once; an upload is never replayed.

**Spelling.** Dropbox promises the stored casing only for the LAST component of `path_display`. `StatAsync` therefore reports the entry's own `name` in the leaf of `ObjectInfo.Path` (the ancestors keep the caller's spelling, which is all the sibling guard compares — the §7.4 ruling), NFC-normalised (ADR-0015). A recursive listing names each ancestor from the ancestor's OWN entry, keyed by `path_lower`, so a descendant whose `path_display` spells an ancestor differently cannot fork the tree.

| Method | Dropbox call |
|---|---|
| `CheckHealthAsync` | `POST users/get_space_usage`, **no retry**; `StorageAuthException` propagates, every other `StorageException` → `HealthResult(false, error)` (FS §4.3) |
| `GetQuotaAsync` | the same call **with retry** (a caller is waiting — §7.4's ruling). `individual` → (`allocation.allocated`, `used`). `team` → the TEAM's space, (`allocation.allocated`, `allocation.used`): comparing a team-wide capacity with one member's usage would over-state the free space by everything the rest of the team holds. A team member with a limit of their own (`user_within_team_space_allocated` > 0) → (that limit, their own `used`). Any other allocation → usage only |
| `StatAsync` | `POST files/get_metadata {path}` → size, `client_modified` (preferred over `server_modified`: it is the time ps-ps set), `content_hash` (kind `dropbox`), `rev` as the ETag, and the provider's spelling of the leaf; `path/not_found` or `path/not_folder` → null, and so is a `deleted` tombstone |
| `ListAsync` | `files/list_folder {path, recursive, limit: 2000}` + `files/list_folder/continue {cursor}` until `has_more` is false; the whole listing is collected (metadata only) and sorted depth-first with each folder's children ordinal — which is exactly the ordinal, segment-by-segment order of the paths. Recursive uses Dropbox's own `recursive: true`, drops the listed folder itself (a recursive listing includes it) by counting `path_lower` segments, and re-roots each entry onto the partition. A missing folder on the FIRST page yields nothing; a failure on a continuation page (an expired cursor answers `reset`) surfaces, because a truncated listing would make a rescan believe the rest had been deleted. At most `MaxListPages` (10 000) pages, a circuit breaker. **Memory:** the listing is held in memory before it is yielded — metadata only, roughly 1 KB per entry, one list alive at a time — so a recursive listing of a 250 000-entry partition costs about 250 MB for the duration of the rescan; a per-folder walk (one `list_folder` chain per folder, as OneDrive's) is the fallback if partitions larger than that come into scope |
| `OpenReadAsync` | `POST files/download` (content host) with `Dropbox-API-Arg {path: "id:…"}` and a `Range` header; the response is released when the stream is disposed. A ranged request answered `200` rather than `206` is refused: serving the whole object to a caller who asked for a window would hand it the wrong bytes |
| `PutAsync` ≤ 150 MiB | `POST files/upload` with `{path, mode:"overwrite", autorename:false, mute:true, strict_conflict:false, client_modified?}` — `client_modified` in whole seconds UTC (Dropbox refuses fractions), and only when the caller named an mtime. The body is streamed and hashed in flight; the response's size AND `content_hash` are checked against what went up, and a disagreement is refused. `UserMeta` and `ContentType` are not stored (the M10 ruling) |
| `PutAsync` > 150 MiB | one internally-driven `DropboxUploadSession` (M10.8): `start`, the caller's whole stream as one part cut into appends of ≤ 150 MiB, `finish`; the content hash is taken in flight and held against the one `finish` reports, and a failure sends nothing further (an abandoned session expires by itself) |
| `MoveAsync` | `files/move_v2 {from_path: "id:…", to_path, autorename:false}`; `to/conflict/file` → destination cleared and the move retried once; `to/conflict/folder` → refused (ADR-0021); any other conflict (`to/conflict/file_ancestor`) surfaces. The result carries the moved object's `content_hash` — it falls out of the response and is the value the caller already held |
| `CopyAsync` | `files/copy_v2`, destination cleared the same way; the result is the copy's own id and `content_hash`. Dropbox stamps the copy's `client_modified` from the source, so nothing extra is needed |
| `DeleteAsync` | `files/delete_v2 {path: "id:…"}`; `path_lookup/not_found` → success (the file lands in Dropbox's own deleted-files history — documented, not relied on) |
| `EnsureFolderAsync` | `files/create_folder_v2 {path, autorename:false}` per level from the partition root down; `path/conflict/folder` → success when the existing folder, statted, carries EXACTLY the requested name (ordinal, NFC) — a case-only match below the partition root is a `StorageConflictException` and nothing below it is created (ADR-0025) — and `path/conflict/file` (a file in the way) surfaces. The levels made are remembered behind a `KeyedAsyncLock` per path, so sixteen racing uploads issue one create per level between them |
| `DeleteFolderIfEmptyAsync` | `files/list_folder {path, limit:1}`; no entries AND no `has_more` → `files/delete_v2 {path}`; never throws |

**Destination clearing (ADR-0021, FS §7).** Dropbox never overwrites on a move or a copy, so every overwrite answers `to/conflict/file`. The occupant is statted, a FILE is deleted **by id** (so a folder that appeared at the name in the meantime can never be what goes), and the transfer is tried exactly once more; a FOLDER is never cleared. **The case rule (all three OAuth adapters, M10 final review):** Drive, OneDrive and Dropbox resolve a destination name case-insensitively, so the occupant the clearing finds may be spelled differently from the destination (`Report.txt` for `report.txt`) — a DIFFERENT object in ps-ps' tree, which the caller never asked to replace. The clearing compares the occupant's provider-reported leaf name (NFC) with the destination's ordinally and, when they differ, refuses the move or copy with a `StorageConflictException` ("… differs from an existing object's only by case …", naming neither path) and deletes nothing; only an exact-name occupant is ever deleted. A case-only rename of the SAME object is never turned into a delete: on Drive the moved file is skipped before the comparison and the rename is Drive's plain `files.update`; on OneDrive and Dropbox the rename is sent as is, and only if the provider answers it with a conflict does the stat find the object itself under its old spelling — which is refused as a conflict (the rename did not happen), not reported done and not deleted. Since M11 Core refuses such a move or copy with a clean `409` before the provider is touched, reading its own index (ADR-0025); the adapters' refusal stays as the backstop for what the index does not know, and a `StorageConflictException` now answers `409` as well (§5.4). **The retry trap (M10.7 ruling):** `move_v2` is retried by the pipeline, and a move whose success was lost in transit is then retried onto its own destination, where Dropbox finds the name occupied by the very object that was just moved there — clearing it would delete the caller's file. The occupant's id decides: equal to the source's on a move means the move already happened, and it is reported as done; equal on a copy means the copy was aimed at its own source, and it is refused rather than deleting the source. A copy retried after a lost success finds its OWN earlier copy (a different id) and clears it like any other occupant — wasteful, never wrong.

**Retried POSTs.** Every Dropbox call is a POST, so each retried one is retried because a repeat after a lost answer is harmless, and says so in a comment where it is made: reads (`get_metadata`, `list_folder`, `list_folder/continue`, `get_space_usage`, `download`) change nothing; `delete_v2` and `create_folder_v2` answer a repeat with the not-found / folder-conflict they already treat as success; `move_v2`/`copy_v2` are safe because of the occupant-id check above. `files/upload` and every data `append_v2` carry the caller's stream and are never retried. `upload_session/start` is retried although a repeat opens a second session — the orphan expires unused after 48 hours; the zero-byte probe append changes nothing; `finish` is retried with the adoption rule of §6.2.

**Dropbox limiter numbers.** One per-partition concurrency limiter of 4 with a queue of 64, a breaker of 5 failures / 60 s inside it, and retry outside both (6 attempts, 500 ms → 60 s jittered) — the OneDrive shape. No shared bucket: Dropbox rate-limits per app and per user and says so in the response. A `429` carries the wait twice, as `Retry-After` and as `error.retry_after` in the body; either is enough and the header wins. `DropboxErrors` parks it in `Exception.Data[DropboxErrors.RetryAfterKey]` and `DropboxPipeline`'s Polly `DelayGenerator` uses it in place of the next rung, **capped at `MaxDelay`**. Only a retryable failure (rate-limited, unavailable) counts towards the breaker: a `409` is an answer, not an outage, however many arrive. Overflow of the queue is local backpressure: `StorageRateLimitedException` ("Dropbox request queue is full"), never retried inside the adapter. **HttpClient timeout (M10.7 fix round):** the named clients `psps.dropbox` and `psps.onedrive` set `HttpClient.Timeout` to infinite — the 100 s default covers sending the body, so a 150 MiB upload on a 10 Mbit/s uplink (~126 s) would be cut off and, carrying a body, never retried. Drive is unaffected: it builds its own `ConfigurableHttpClient` through the Google library, and its bodies are at most 8 MiB. **Attempt timeout (M10.7 fix round 2):** with `HttpClient.Timeout` off, each attempt is bounded by the client itself — `DropboxResilienceOptions.AttemptTimeout` / `OneDriveResilienceOptions.AttemptTimeout`, default 100 s. A linked token with that deadline covers the access-token fetch (the token endpoint shares the client) on every attempt, and the send of every request that carries no caller body — RPC/Graph calls in full, downloads up to their response headers, and on OneDrive the raw-client calls too (the redirect follow, the copy-monitor poll, the upload-session probe and abort). The deadline is disposed as soon as the response is handed back, so a download's stream is never tied to it. A deadline that fires while the caller's token is not cancelled surfaces as a retryable `StorageUnavailableException` that the breaker counts, and the attempt's limiter permit is released — so four half-open connections cannot wedge a partition. The caller's own cancellation still surfaces as `OperationCanceledException`. Both the deadline itself and a `Retry-After` HTTP-date (§5.4 below) are measured on the `TimeProvider` the client was built with — `TimeProvider.System` in production, a fake one in a test — so nothing about the mechanism depends on the wall clock.

**Response-wait timer (M11.4).** An upload's own body — `files/upload`, a OneDrive simple put, a session fragment/append, the PUT or POST that COMPLETES a session — is the caller's forward-only stream, and bounding its SEND by `AttemptTimeout` would cut off a slow line partway through a multi-gigabyte transfer. Such a send is therefore unbounded while the body streams (bounded only by the caller's own token), and a `ResponseWaitContent` wrapper around the request's content signals the moment every byte of it has gone out; only THEN does a timer start counting toward `ResponseWaitTimeout` (default 5 min, both `ResilienceOptions`) — or, for the request that completes a session, the longer `CompleteAttemptTimeout` (10 min) — for a RESPONSE. A body still streaming, however slowly, is never cut off by either timer; a body that landed but drew no answer is, and maps to `StorageUnavailableException` exactly as the ordinary attempt timeout does.

**Error mapping (§5.4).** For a `409` the `error_summary` tags decide (Dropbox's trailing dots stripped; a summary that is not made of Dropbox-shaped tags — lower-case words and underscores — yields none, so arbitrary text never reaches the exception's own message): any `not_found`/`not_folder`/`not_file` tag → `StorageNotFoundException`; `conflict` → `StorageConflictException`; `insufficient_space` → `StorageQuotaExceededException`; `too_many_write_operations` (Dropbox's namespace lock — a later attempt succeeds) → `StorageRateLimitedException`; any other tag (`disallowed_name`, `malformed_path`, …) → a plain, non-retryable `StorageException`. Otherwise the status: `401`/`403` (and the `expired_access_token`/`invalid_access_token` tags) → `StorageAuthException`; `429` → `StorageRateLimitedException`; `5xx` and transport failures → `StorageUnavailableException`; `400` (a plain-text body) → a plain `StorageException`. A token-endpoint refusal → `StorageAuthException`, with `invalid_grant` marked permanent in `Exception.Data[DropboxErrors.PermanentAuthKey]`. The normalised summary is parked in `Exception.Data[DropboxErrors.SummaryKey]` for the callers that must tell `to/conflict/file` from `to/conflict/folder`; it never chooses an exception type a second time. `error_summary` is the provider message, dropped WHOLE when it carries a credential: the §7.4 markers except a bare `access_token` (Dropbox's own tags contain it), plus `access_token` as a field (`access_token=`, `"access_token":`) and a bare short-lived token by its `sl.` shape; the underlying exception is left off the inner chain whenever anything in that chain carries one. **Bounded error bodies (M11.4):** the same cap and the same fallback as §7.4's — read at most `DropboxResilienceOptions.MaxErrorBodyBytes` (default 64 KiB); a truncated body parses no tags and maps by status alone.

### 7.6 Provider hash algorithms for scrub

`Psps.Core.Hashing` implements: MD5, SHA-256, **QuickXorHash** (OneDrive, spec published by Microsoft), **Dropbox content hash** (SHA-256 of concatenated SHA-256s of 4 MiB blocks), and **S3 composite ETag**. Uploads and full scrubs compute all of them in one pass so `blobs.provider_hash` / `provider_hash_kind` hold the value comparable with the blob's current partition (recomputed on migration). Metadata scrub compares the stored value with what `StatAsync` returns.

`ProviderHashKinds.ForCapabilities(caps)` names which kind a partition's provider speaks (`ProviderMd5 → md5`, `ProviderSha256 → sha256`, `ProviderQuickXor → quickxor`, `ProviderDropboxHash → dropbox`, none → null, e.g. LocalFs), and `ProviderHasher(kind)` computes exactly that one over a stream. The **composite ETag is the exception**: it is the MD5 of the per-part MD5s, so it depends on boundaries that no longer exist once the object is whole, and `ProviderHasher` refuses the kind (`NotSupportedException`) rather than substituting a plain MD5 that would report every multipart object as corrupt. A blob whose stored kind is `composite-etag` keeps whatever the upload recorded.

**Vector sources.** QuickXorHash is a hand-rolled 160-bit ring (the byte at index `i` XORed in at bit `11 * i mod 160`, then the little-endian length XORed into the last eight bytes) and is only trustworthy against values somebody else produced: `QuickXorHashTests` carries rclone's `backend/onedrive/quickxorhash/quickxorhash_test.go` `testVectors` table verbatim (commit `04d49bf0ea201ba56cf861cbf8b25c7442225543`, 2025-09-15, MIT), all 70 rows, at every append size rclone itself tests. The Dropbox content hash is checked against `System.Security.Cryptography.SHA256` spelled out block by block the way Dropbox's published reference does — including that a zero-byte file has **no** blocks, so its hash is SHA-256 of nothing rather than of one empty block. Both export and re-import mid-message, so a scrub can hash a multi-gigabyte object as it streams past without holding a block.

### 7.7 Box (post-v1)

Same shape as OneDrive; chunked upload API ≥ 20 MB; deferred to IMPLEMENTATION_PLAN M11.

---

## 8. Core services

### 8.1 PlacementEngine (pure)

```csharp
public sealed class PlacementEngine(IClock clock)
{
    public PlacementResult Choose(PlacementRequest req, IReadOnlyList<PartitionSnapshot> partitions, IReadOnlyList<PlacementRule> rules);
}
public sealed record PlacementRequest(VirtualPath Path, long? Size, string? OverridePartition, string? ExcludePartitionId);
public sealed record PlacementResult(PlacementRule? MatchedRule, IReadOnlyList<Candidate> Candidates, IReadOnlyList<Rejected> Rejected);
```

Implements FS §5.4 exactly. `PartitionSnapshot` is an immutable copy (id, name, state, tags, priority, capacity, used, reserved, headroom). Glob matching: convert to regex once per rule (cached) with `**` = any depth, `*` = within segment, `?`, `[...]`. Rules are validated on `PUT /v1/rules`: unknown partition names/tags → `400 RuleValidation`; `fallback: fail` with empty targets → error.

`ReservationService` wraps the engine: `TryReserve(partitionId, bytes, ownerKind, ownerId)` in one short transaction inserts a `reservations` row and bumps the cached counter (`UPDATE partitions SET reserved_bytes = reserved_bytes + ? WHERE id = ? AND capacity − used − reserved − headroom ≥ ?` → 0 rows means lost the race → roll back, next candidate). `Release(reservationId)` deletes the row and decrements the counter.

### 8.2 NamespaceService

Create folder (mkdir -p in one tx), move (file: index tx + adapter move, compensating index rollback if the adapter fails; folder: see below), copy, delete, list, stat. Every operation is written so that it is safe to re-run (idempotent) because jobs may be retried.

**Path locks.** `EnsureFolderAsync`, `MoveAsync` (both ends), `CopyAsync` (destination), `DeleteAsync`,
`DeleteVolumeIfNoFilesAsync` (the volume, i.e. S3 `DeleteBucket`), `UploadService.PutAsync`,
`UploadSessionService.BeginAsync` and `UploadSessionService.CompleteAsync` each start with one
`JobService.EnsureNotLockedAsync(path)` call, before any read, adapter call or transaction, so a refused write
changes nothing. A resumable session is checked at both ends because `upload.sessionTtl` is a day: a session
begun long before a folder job existed must not land a live file inside the subtree that job is deleting or
copying into. The part writes are not checked — they forward bytes to a provider temporary and put nothing in
the locked tree. `DeleteVolumeIfNoFilesAsync` needs the check even though it counts live files first: a
`folder-copy` that has created its destination folder rows, and a `folder-delete` that has trashed everything
but not yet removed its folder rows, both count zero. A queued or running job's locked prefix refuses a write **at or under** it and a write to any
of its **ancestors** — while `/a/b` is locked, `rm -r /a` is refused too, because it would delete the subtree
the job is working in. Reads, listings and stat are never blocked (FS §3.3). One exception to the ancestor
rule: `EnsureFolderAsync` on a folder that **already exists** writes no row and so is not checked at all —
otherwise a folder job on `/photos/2024` would refuse every upload anywhere under `/photos`, because an upload
does `mkdir -p` on its parents first.

**Folder operations are jobs.** A folder move, copy or recursive delete over a subtree holding **at least one
file** becomes a job and the caller is answered `202` with the job row (`DeleteOutcome(Job?)`,
`MoveOutcome(NodeInfo?, Job?)`; REST `DELETE /v1/files?recursive=true`, `POST /v1/files/move|copy`). A subtree
holding **no files at all** is pure index work with nothing to checkpoint, so it still happens synchronously
and answers `204`/`200` with the node. The handlers live in `Psps.Core/Jobs/Handlers/Folder{Move,Copy,Delete}Job.cs`;
`NamespaceService.Folders.cs` owns the decision, the enqueue and the index helpers they share. Each handler
streams the subtree's live files in path order, checkpoints every 100 files
(`FolderJobCheckpoint(lastPath, done, bytesDone)`), and checks the job's cancel flag between every one.
`partition_ids` is the distinct set of `blobs.partition_id` under the subtree, read in one query at enqueue,
and so is `bytesTotal` (`SUM(size)` over the subtree's live files). `bytesTotal` lives in the job's PARAMETERS
rather than being measured by the handler, because a `folder-delete` can never re-measure it: a trashed file
is out of the live set, so a handler that asked would only ever be told what remains. That is also why the
delete's `bytesDone` is DERIVED (`bytesTotal - remaining bytes`) exactly as its `done` is, while move and copy
accumulate theirs across the walk and carry them in the checkpoint. `progress.bytesTotal` is therefore the
size of the job, not a copy of `bytesDone` (FS §16). Each handler also calls `IUnitOfWork.ResetTracking()` at
every checkpoint: one DI scope, and therefore one `DbContext`, lives for the whole run of a job, and an
untouched change tracker would grow by one entity per file and make each later write scan all of them.

**Folder move detail**: in one transaction the job row is created with `locked_prefixes_json = [old, new]` and the subtree paths are rewritten. The `folder-move` job then, per file in path order with checkpointing: `adapter.MoveAsync(ref → new provider path)` and update `blobs.provider_ref` (for reference nodes there is nothing to move). Until a file's turn, its `provider_ref` still points at the old location, so reads keep working. Because both prefixes are locked, nothing can be written into the vacated old paths or the not-yet-populated new paths, so no clobbering or name conflicts are possible. A resumed run probes the first 100 files after the checkpoint with `adapter.StatAsync` of their new provider path, so a file the dead attempt had already moved past its last checkpoint is skipped rather than moved onto itself. The job finishes with `DeleteFolderIfEmptyAsync` on each old provider folder, deepest first, on every partition involved, then clears the locks. An existing destination **file** is refused as `AlreadyExists` unless `overwrite`, in which case it goes to the trash before the rewrite; an existing destination **folder** is a `Conflict` either way, because merging two trees is not a move.

**Folder delete detail**: `folder-delete` locks `[path]` and sends every file under it to the trash through `TrashService.TrashFileAsync` (reason `delete`) — or, with the admin-only `permanent` flag (authorised at the REST layer before the enqueue), through `BlobService`'s last-reference removal, which is the only path in the job that can delete a provider object (FS §7). Resume needs no bookkeeping: a file already trashed is no longer live, so the same "stream the live files under this path" query never hands it back twice. The folder rows go last, deepest-first in one transaction, and each removed folder path is then offered to `DeleteFolderIfEmptyAsync` on every partition involved.

**A cancelled or failed folder job.** The handler stops between files (the cancel flag is read between every one; a provider failure propagates out of the file it happened on), the dispatcher writes the terminal status, and `JobService`'s lock check ignores terminal jobs — so the locked prefixes are free again at once. What is left behind is a part-done operation, and every part of it is correct: after a `folder-move` the index is already at the new paths and each file's `provider_ref` still says exactly where its object is, so reads work for moved and unmoved files alike; a `folder-delete` has trashed a prefix of the subtree and left the rest live, with the folder rows intact because they go last; a `folder-copy` has built part of the destination and touched nothing at the source. The operation is finished by **re-queuing the job** (`status` back to `queued`, checkpoint kept), which resumes after the checkpoint and skips what is already done. Nothing is rolled back, and a `retry` endpoint is later-milestone scope.

**Folder copy detail**: `folder-copy` locks `[to]` only — the source is read, never written. It mirrors the source's folder rows under the destination up front (so empty folders survive the copy) and then copies each file through the ordinary single-file `NamespaceService.CopyAsync`, which makes the copy dedup-aware for free: a reference and no bytes at all under `dedup.mode: reference`, a real placement-driven object copy with it off. A destination that already holds the source file's content is this job's own earlier work and is skipped. Rescan of a partition that has locked prefixes is refused (`JobConflict`).

### 8.3 BlobService / dedup

- `FindLiveBlob(sha256, size)` limited to partitions in `active|readonly`.
- `AddReference(blob, node)`, `RemoveReference(blob, node)`. The **holder rule** (§3.3): the object always sits at the holder's location. When the holder changes, the object is physically moved (`adapter.MoveAsync`) in the same operation, and if that move fails the triggering operation fails — better a failed delete than a dangling reference. Holder selection, deterministic: the live node with the lexicographically smallest path; if there is no live node, the trashed node with the smallest `trashed_at` then id.
- Cases: (a) trash/delete the canonical node while live references exist → move object to the new canonical's path, `is_canonical` flips, the trashed node has no `trash_provider_ref`. (b) Trash the last live reference → move object to `.psps-trash/<nodeId>/<name>` (+ sidecar), that node becomes holder. (c) Restore a trashed node while a live canonical exists → it becomes a reference (nothing moves). (d) Restore a trashed node while no live node exists → it becomes canonical: object moves from the holder's trash slot to the restored path; if the restored node was not the holder, the old holder stays trashed without an object. (e) Purge a trashed node that is the holder while `ref_count > 1` → move the object to the next holder's trash slot, then drop the reference; purge of the last reference deletes the object (§8.4).

### 8.4 TrashService

Trash = node with `state = trashed`, `trash_original_path`, `trash_reason`, and — when the node is the blob's holder — `trash_provider_ref` (= location under `.psps-trash/<nodeId>/<name>`). Trashing the holder also writes `.psps-trash/<nodeId>/.psps-meta.json` (`{ originalPath, reason, trashedAt, sha256, size }`) so rescan/rebuild can reconstruct the entry. Restore = §8.3 cases (c)/(d), set `state = live`, recompute `path`, create parent folders. Purge = `RemoveReference`: `ref_count--`; if the purged node was the holder and references remain → re-home per §8.3 (e); if `ref_count` reaches 0 → `adapter.DeleteAsync` (object and sidecar) → delete blob row → `used_bytes -= size`. Either way, once a slot is empty it is offered to `adapter.DeleteFolderIfEmptyAsync` so a purge leaves no empty `.psps-trash/<nodeId>/` behind — a folder removal, not an object delete (FS §7), best effort and after its contents have gone. Import conflicts found by rescan (FS §4.4) are created directly as trashed holder nodes by moving the object into a fresh `.psps-trash/<nodeId>/` slot. `trash-purge` job runs daily. A trashed node whose partition was force-removed (FS §4.2) keeps `state = trashed` and its trash columns but loses `blob_id` — `blobs.partition_id` is a RESTRICT FK on the removed partition — so it lists and purges (index-only, no adapter call) while `RestoreAsync` answers `PartitionUnavailableException` (503): there is no object left to restore from.

### 8.5 ShareService

Token = 32 random bytes base64url (43 chars, `ShareToken`); store SHA-256 hex. URL = `{publicUrl}/s/{token}`. Download increments `downloads` atomically with `UPDATE … WHERE downloads < max_downloads` semantics — one conditional statement (`IShareRepository.TryConsumeDownloadAsync`), so two downloads racing for the last permit cannot both win; "no row updated" is the answer that refuses the body.

**State**, computed by `ShareService.StateOf(share, node, now)` and never stored, with precedence `Revoked > Expired > Exhausted > Dangling > Active`: *Revoked* = `revoked_at` set; *Expired* = `expires_at <= now` — EXCLUSIVE, the same predicate as the counter's `expires_at > now`, so no share can read `Active` and then be refused its body; *Exhausted* = `max_downloads` set and `downloads >= max_downloads`; *Dangling* = the node is gone, not `live`, or not a file.

**Counting a download.** `ShareService.TryConsumeAsync` is called once per `GET` that is about to stream a body (200 or 206), after the password and conditional checks and before the first byte. `HEAD` and `304` never call it. A `false` — the row stopped qualifying between the resolve and the stream, e.g. a concurrent download took the last permit — is a `404`, not a short body. It is called **after `DownloadService.OpenAsync` has returned the stream** and before the copy: opening writes no byte, so "before the first byte" still holds, while a partition that went disabled or a provider that errored now costs the caller a `502`/`503` instead of a permit — on a `maxDownloads: 1` link, spending the permit on a transient outage would destroy the link and the retry would be indistinguishable from the link having been used. The `false` branch throws with the stream inside an `await using`, so nothing is left open.

**Resolve order** (`ShareService.ResolveAsync`), fixed because each step leaks less than the one after it:

1. `ShareToken.LooksValid` — shape only, so a garbage path never costs a query;
2. `GetByTokenHash(SHA-256(token))`; no row → gone;
3. **the lockout, before the state** — otherwise a locked-out guesser could read off the answer whether the share is still alive;
4. `StateOf != Active` → gone;
5. the password: none supplied → `UnauthorizedException`; wrong → one `ShareLockout.RecordFailure` then the same `UnauthorizedException`; right → `ShareLockout.Reset`;
6. blob + partition through `DownloadService.ResolveContentAsync` — the same helper the authenticated download uses, so the public route cannot drift from it when the rule changes → `ShareAccess`, which `DownloadService.OpenAsync(NodeInfo, …)` then streams without looking the file up again.

A live file node holding no blob is an index inconsistency, not a fact about the share, so that one branch answers `share not found` rather than naming the user's path to an anonymous caller. A missing blob row still propagates as `BlobNotFound`, and a disabled or unreachable partition as `PartitionUnavailable` → 503 (FS §10: honest about a backend outage, silent about which partition).

"Gone" is always `NotFoundException("share not found")` — revoked, expired, exhausted, dangling and never-existed are indistinguishable (FS §10).

**The lockout store.** `ShareLockout` is a process-wide singleton: a `ConcurrentDictionary` keyed by **share id** (never by the token, which is a secret and outlives no request) of `(failures, lockedUntil?)`. The 10th consecutive failure sets `lockedUntil = now + 15 min` and resets the counter, so a lock that elapses costs the next attempt the full ten again; `IsLocked` reports the time left, which the HTTP layer sends as `Retry-After` on the `429`. In memory and not in the index on purpose — it defends against online guessing, which a restart does not help an attacker resume any faster than starting over, and a row per wrong password would hand an anonymous endpoint a write amplifier. Entries whose lock has elapsed are swept opportunistically on `RecordFailure`, and only once the table holds more than 64 tracked entries — below that the sweep would cost more than the handful of rows it could reclaim; the rest are bounded by the number of shares that exist, since a failure is only recorded for a share that was found.

**Password hashing.** `Konscious.Security.Cryptography.Argon2` (the spec's first option; chosen over Isopoh as the narrower dependency), behind `IPasswordHasher` so `Psps.Core` references no hashing package. Argon2id, **m = 65536 KiB, t = 3, p = 1**, a fresh 16-byte salt and a 32-byte tag, stored as the standard PHC string:

```
$argon2id$v=19$m=65536,t=3,p=1$<base64 salt, no padding>$<base64 hash, no padding>
```

`Verify` re-derives with the parameters embedded in the stored string, not with the constants above, so raising the cost later keeps every password written before the change verifiable — the new cost applies the next time that password is hashed. A string this implementation cannot read (another variant or version, a cost field out of range, base64 that does not decode) is `false`, never an exception.

### 8.6 RebalanceService

`Plan(mode)` produces `moves: [{ blobId, from, to, size }]`. `rules`: for each live blob whose canonical node's path, evaluated by the engine with `ExcludePartitionId = current`, yields a *different* first candidate that is in the rule's explicit targets (not fallback) → move. `even`: greedy — compute target fill ratio, repeatedly move the largest blob from the fullest partition to the emptiest that has room, until every partition is within 2 % of target or no move improves the spread. Plans are stored; `Apply` enqueues a `rebalance` job that executes `migrate` steps sequentially with checkpoints (`moves_done`).

The planning itself is a PURE function — `Psps.Core.Services.Rebalance.RebalancePlanner.Rules(blobs, partitions, rules)` / `.Even(blobs, partitions, tolerance = 0.02)` over `RebalanceBlob(blobId, size, partitionId, livePath)` and `PartitionSnapshot` — so both modes are a table test and neither can reach the index or a provider. Both work on a SIMULATED copy of each partition's `used_bytes`, updated as each move is planned, so a plan never promises the same free bytes twice. `Rules` calls `PlacementEngine.Choose` per blob with `ExcludePartitionId = current` and then filters the candidates by `PlacementEngine.ExplicitTargets(rule, partitions)` — the FS §5.4 step-2 expansion WITHOUT the fallback tail, which is what makes "fallback ordering never moves anything" a property of the code rather than of a comment; a blob already on an explicit target, a blob no rule matches and a blob whose holder is trashed (`livePath == null`) are all skipped. `Even` considers only `active` partitions with a known effective capacity, treats `FreeBytes` (capacity − used − reserved − headroom) as the room a destination has, and takes, per (fullest, emptiest) pair, the largest blob no bigger than the bytes that would equalise the pair — falling back to the smallest blob that fits — accepting it only when the spread over ALL eligible partitions strictly decreases. Each blob moves at most once, which bounds the loop.

`RebalanceService(blobs, nodes, partitions, rules, plans, jobs, clock)` is the impure half: it streams `IBlobRepository.StreamAllAsync` and joins each blob's holder node for its live path, snapshots every partition (the engine already refuses a non-active candidate, and `rules` must be able to see a read-only partition its rule NAMED so it does not move a blob that is already where it belongs), sweeps `IRebalancePlanRepository.DeleteExpiredAsync(now)` on every `PlanAsync` (which spares applied plans while their job can still read them, and takes them once that job is terminal and the plan is older than `RebalancePlan.AppliedRetention`, §3.2), and stores the plan with `expires_at = now + 1 h` unless `dryRun`. `GetPlanAsync`/`ApplyAsync` still answer `404` for any plan past its `expires_at`: the row surviving is for the job, not for the API. `ApplyAsync` enqueues `EnqueueJob(Rebalance, RebalanceParams(planId), distinct(from ∪ to), [])` and stamps `applied_job_id` inside ONE `IUnitOfWork.RunInTransactionAsync`, the way `PartitionService` starts a drain: the singleton kind's `409` rolls the stamp back with it, so a refusal leaves the plan appliable, and no job is ever queued against a plan that is still unstamped — which the expiry sweep would delete under it. No locked prefixes, for the same reason a drain declares none.

`Psps.Core.Jobs.Handlers.RebalanceJob` (kind `rebalance`, a singleton kind) re-reads the plan row, walks its moves from `RebalanceCheckpoint(movesDone, bytesDone, skipped)`, and per move re-reads the blob (gone, or no longer on `from` → skip), re-reads the target partition and calls `MigrateAsync`. It skips the drain's list plus `ValidationException` — a drain chooses its own targets, so a validation error there is a bug, while a rebalance executes a target chosen up to an hour earlier, and "that partition is read-only now" is the operator having changed their mind. The cancel poll sits before the checkpoint for the same reason as the drain's. `moved` is reported as `movesDone − skipped` rather than counted separately, so a resumed run's report is still right, and the result is `RebalanceResult(moved, skipped, bytes)`.

`Psps.Core.Services.BlobMigrator.MigrateAsync(blob, target, jobId, IProgress<long>? bytes, ct)` is the ONE cross-partition mover; `migrate`, `drain` and `rebalance` all go through it. Validate (target ≠ source; source **and** target not `disabled`/`unreachable`, which is `PartitionUnavailableException` so a bulk mover can skip and retry; target `active`, which is `ValidationException` for a `readonly` or `draining` one) → `EnsureNotLockedAsync` on a live holder's path → create a `job` reservation on the target (`owner_id` = the job id) → `EnsureFolderAsync` the destination's parent → `BeginUploadAsync` on the target to a `.psps-upload-<ulid>-<name>` temporary beside the destination (or `PutAsync` if size ≤ `upload.partSize`) → stream from the source through `GovernedReadStream` (the `jobs.maxBytesPerSecond` bucket), `ProgressReadStream` (which reports the bytes moved, as increments, to `bytes`), `HashStateStream` and `LengthCheckedReadStream(blob.size)`, forwarding parts strictly in order through `PartWindowStream` and refusing to continue when the target did not read a part to its end (§6.2, §5: an under-consumed part would otherwise surface as a false hash mismatch and mark a healthy blob corrupt on the strength of a target-side fault) → verify SHA-256 → move temp to the **holder's location on the target** (the canonical live path, or `.psps-trash/<holderNodeId>/<name>` plus a copied sidecar when the holder is trashed) → commit `blob.partition_id`, `provider_ref`, `provider_hash`/`provider_hash_kind` as the target reported them, the holder's `trash_provider_ref` if trashed, `used_bytes` on both partitions and the reservation release, all in one transaction → delete the source object (and sidecar). Node paths unchanged. Reads during migration go to the old location until the commit.

Three properties make it safe to run concurrently with everything else. **The commit is a compare-and-swap**: it re-reads the blob **and, for a trashed holder, the holder node** inside the transaction, before either is written, and throws `MigrationSupersededException` unless `partition_id`, `holder_node_id` and `provider_ref` — and the holder's `state` and `trash_provider_ref` — are still the ones the copy started from — the transaction rolls back and the caller's `catch` deletes the (index-less, brand-new) copy on the target and its sidecar. That is what lets a drain and a folder job touch the same blob without a lock spanning the transfer; a live holder's path is still locked for the job's lifetime, exactly as a folder move locks its subtree, because the object lands on that path. **A SHA-256 mismatch** deletes only the target temporary, marks the blob `hash-mismatch` in a transaction of its own and throws `IntegrityException`; the source object is never touched. **The source delete is best effort and last**, after the index commit — a refused delete is logged at Warning with the blob and partition ids only (never a user path) and the migration still succeeds, because the index already describes the target copy.

`Psps.Core.Jobs.Handlers.DrainJob` (kind `drain`, a singleton kind) is the bulk caller. Parameters are `DrainParams(partitionId)` — no target list, because targets are re-chosen per blob for the hours a drain can take. It walks `IBlobRepository.StreamByPartitionAsync(partitionId, afterId)` (keyset on `id`), and per blob: re-reads the partition row and finishes early when it is no longer `draining`; chooses `PlacementService.ChooseAsync(holder live path ∣ holder `trash_original_path`, blob.size, overridePartition: null, excludePartitionId: the draining partition)` and takes the first candidate; calls `MigrateAsync`; then polls `cancel_requested` and writes `DrainCheckpoint(lastBlobId, pass, done, bytesDone, skippedThisPass, lastSkipReason)` with progress (the skip count and the reason both reset at a pass boundary, so a failure never names a reason from an earlier pass, and every remembered reason names its blob id), and calls `IUnitOfWork.ResetTracking()`. The cancel poll is deliberately *before* the checkpoint, not at the top of the next item, so a cancel that arrives during a transfer stops the drain at the end of that blob rather than at the end of the next one. (It is no longer load-bearing for correctness: a checkpoint is a narrow write of `progress_json` and `checkpoint_json` alone and cannot stamp `cancel_requested` back to false, §8.9.) The drain performs no provider I/O of its own — in particular no delete: the only delete in a migration is the source delete `BlobMigrator` makes after its own commit (FS §7).

`InsufficientStorageException`, `PartitionUnavailableException`, `JobConflictException`, `MigrationSupersededException`, `IntegrityException`, `NotFoundException` (a holder node or partition row that is no longer there) and `InvalidPathException` (a holder whose recorded path will not parse, which the trash slot's own object name is derived from) are **skipped** and counted; anything else (a `ValidationException` from the migrator means the drain chose an illegal target, i.e. a bug) fails the job. At the end of a pass: `CountBlobsAsync == 0` → re-read the row and set `drained = true` if it is still `draining`, the re-read and the write inside one `RunInTransactionAsync` (the partition write is a whole-row write, so a `PATCH` committing between a bare read and a bare write would be silently undone), report `DrainResult(migrated, bytes, passes)`, done. Otherwise a pass that migrated something runs again from `lastBlobId = null` — there is no cap on the number of passes, and none is needed: a pass only runs again after the one before it moved at least one blob off the partition, and nothing is ever placed on a draining partition, so the blob count strictly decreases and the loop is bounded by it. Only a pass that migrated nothing throws `"<n> blob(s) could not be migrated off '<name>': <reason>"` → `failed`.

`PartitionService.UpdateAsync` is what creates the job: `partitions.UpdateAsync` + `JobService.EnqueueAsync(EnqueueJob(Drain, DrainParams, [id], []))` inside one `RunInTransactionAsync`, so the singleton kind's `409` rolls the state write back with it. It declares the partition and **no** locked prefixes — a drain rewrites no virtual path, and the compare-and-swap commit above is what makes that safe. Leaving `draining` cancels the active drain whose parameters name this partition and clears `drained`. The REST layer answers the patch `200` with `X-Psps-Job: <jobId>`.

### 8.7 IntegrityService

`IntegrityService` owns the JUDGEMENT about one blob; `ScrubJob` owns the walk.

`VerifyMetadataAsync(blob, holder, partition, adapter)` stats `BlobService.LocationOf(holder)` — the mirrored
live path, or the holder's `.psps-trash/<nodeId>/` slot — and decides: absent → `missing` (`object not found at
<location>`); a different size → `size-mismatch` (`expected <n>, provider reports <m>`); a provider hash that
disagrees, when BOTH sides have one and name the same kind (ADR-0016) → `hash-mismatch` (`<kind> expected <a>
got <b>`); anything else → `ok`, with the detail `size only` when no comparable hash existed. A
`StorageNotFoundException` is `missing`; any other `StorageException` is `unverifiable` carrying the
provider's own message (adapters scrub credentials out of those before they raise).

`VerifyFullAsync` streams `OpenReadAsync` past a 256 KiB buffer, recomputing SHA-256 and — when the blob has
no `provider_hash_kind` yet — the partition's own hash through `ProviderHasher`, so a full pass can LEARN a
provider hash the blob never had. That value is recorded only when the bytes verified: storing a hash computed
over content already known to be wrong would make the corruption the new baseline. Short read →
`size-mismatch`; SHA-256 that differs → `hash-mismatch` (`sha256 expected <a> got <b>`).

The verdict is written by COMPARE-AND-UPDATE on the identity it was decided from
(`IBlobRepository.TryStampVerdictAsync`, one narrow UPDATE whose WHERE clause carries `partition_id`,
`holder_node_id` and `provider_ref`): a scrub runs for hours and `IBlobRepository.UpdateAsync` writes every
column but `ref_count`, so stamping the caller's snapshot would silently undo an overwrite or a migration
that committed while the blob was being read. A scrub declares no partitions, so it runs beside a drain, and
a blob the drain moved mid-check would otherwise be recorded `missing` on the strength of a source object
that was deleted on purpose. A blob whose row moved is therefore left alone: the verify answers null, the
scrub counts it `skipped`, and the move is logged at Information with the blob id alone. `BlobMigrator`'s
hash-mismatch mark and the rescan's match/mismatch stamp go through the same call.

`ScrubJob` walks `StreamAllAsync(afterId)` (or `StreamByPartitionAsync` for a partition-scoped run) and
checkpoints `ScrubCheckpoint(LastBlobId, …counts)` after every blob, polling `IsCancelRequestedAsync` between
them and calling `uow.ResetTracking()` at each checkpoint. Adapters are resolved once per partition. A
partition that is not `active`/`readonly`/`draining`, or whose adapter will not build, yields no adapter and
its blobs are counted as skipped with their rows untouched; a blob whose holder node is gone is skipped and
logged rather than failing the sweep. A sampled `full` scrub draws per blob from a `Random` seeded with an
FNV-1a over the JOB id and the BLOB id — not `string.GetHashCode()`, which is randomised per process — so a
job re-queued after a crash resumes on the same sample it started with. The job declares no partitions and no
locked prefixes: it only ever reads, and `JobKinds.Singletons` is what keeps two scrubs apart.

`ListIssuesAsync` pages the non-`ok` blobs (`ListByVerifyStatusAsync`, cursor = base64url of the last id) and
resolves each one's references through `INodeRepository.ListByBlobAsync`, reporting live paths as they are and
a trashed one as its `originalPath` marked `(trash)` — a blob id names nothing an operator can go and look at.
`CountsAsync` is the `integrity` block of `GET /v1/status`. `EnqueueScrubAsync` is what
`POST /v1/integrity/scrub` calls: it refuses an unknown level or a `samplePercent` outside 0–100 with
`Validation`, and an unknown partition with `NotFound`, before any job exists.

### 8.8 IndexService

Snapshot (`IndexSnapshotService`, driven by the `index-snapshot` job on `index.snapshotSchedule` and by `POST /v1/index/snapshot`): `VACUUM INTO` and gzip into `<dataDir>/snapshots/` — the index is the server's own file, not a user file, so the "never buffer on disk" rule does not apply to it, and both working files are deleted whether the run succeeds or fails — then `PutAsync` to `.psps-index/psps-index-<yyyyMMddTHHmmssZ>.db.gz` on each target partition, record in `index_snapshots`, delete oldest beyond `snapshotsToKeep`. Targets are the partitions tagged `index-backup` in any state but `disabled`/`unreachable`, else every `active` one. Each target is tried on its own: a partition that refuses its copy is logged (by name, never by config) and stepped over, and the job fails only when NOTHING accepted the snapshot. The cancel flag is polled between partitions and again just before each checkpoint (polled before it, so the run stops one partition earlier; the checkpoint's own write is narrow, §8.9, which is what makes a cancel landing inside that window harmless), and a cancelled run stops on a finished partition, never half of one. The checkpoint is `{ name, donePartitionIds }`, written after every partition, so a resumed run uploads only the partitions it has not reached — from the SAME local file if it is still there, else starting over under a fresh name, because one name must mean one database. The job result is `{ name, size, partitionIds, deleted }`; `name` is what a restore asks for. The retention delete is one of FS §7's closed list of code paths allowed to delete a provider object, and a row outlives a delete that failed so the next run tries again. `GET /v1/index/snapshots` lists the rows newest first; deleting a partition cascades its rows away.

Restore: either the CLI bootstrap (`psps index restore`, FS §11) — it runs the adapter locally (it references the adapter assemblies), lists `IndexPaths.Prefix` non-recursively, filters by `IndexPaths.IsSnapshotName`, picks the newest name or the one `--snapshot` gives, and streams it through `GZipStream` into `<dataDir>/psps.db` (`CreateNew`, partial file deleted on any failure) — or `PSPS_RESTORE_FROM=<file>`, which `IndexRestore.ApplyAsync` handles FIRST in `StartupInitializer`, before migrations, unpacking a `.db.gz` or copying a plain `.db` through a `.restoring` staging file. Both refuse when `psps.db` already exists.

Rescan (`RescanService`, driven by the `rescan` job, `POST /v1/partitions/{id}/rescan`, and the initial rescan `PartitionService.AddAsync` enqueues over a non-empty root): `PartitionService.RescanAsync` refuses with `JobConflict` when `JobService.FindLockingJobAsync` finds a queued or running job that declares this partition AND holds at least one locked prefix — a job holding no locks only reads, and a rescan must not be held back by the weekly scrub. `drain` and `rescan` are additionally mutually exclusive KINDS (`JobService.FindActiveByKindAsync`), whichever partition each one names: a drain declares only its source but writes onto the targets it places blobs on, and a rescan of such a target would meet an object in the window between `BlobMigrator`'s `MoveAsync` to the final path and its compare-and-swap commit, judge it an import conflict and move it into a trash slot under the commit's feet. So `RescanAsync` answers `JobConflict` while any drain is queued or running, and a PATCH entering `draining` answers `JobConflict` while any rescan is (checked before any field is written and again inside the state+enqueue transaction). Three phases.

(1) `ListAsync(root, recursive: true)`, streamed, folders skipped. Each object is classified by its first segment (`SpecialNames`), plus its NAME for an upload temporary, which is written beside its destination and can therefore sit at any depth: `.psps-index/` is stepped over; `.psps-trash/<nodeId>/<name>` is matched against the trashed node of that id, or rebuilt from the slot's `.psps-meta.json` (`TrashSidecar.FromJson`) keeping the slot's own id so the object's location stays valid — the sidecar itself is never counted as an object; a `.psps-upload-*` older than `upload.sessionTtl` that no `uploads.temp_path` claims is counted (the same rule `UploadCleanupJob` deletes by, "no mtime is not old age" included); anything else is a user object, parsed through `VirtualPath.TryParse` (which NFC-normalises, ADR-0015) and then imported, matched, or — when the path is already taken by a live node whose blob is not this object — MOVED into a fresh trash slot with a sidecar and `reason = import-conflict`. Each object is reconciled in its own short transaction; a failure on one is logged, counted as `skipped`, and the walk carries on. A match's or mismatch's verdict — `verify_status`, `verify_detail`, `last_verified_at` and the `provider_ref` the walk just proved — is written by compare-and-update on the identity the row was read with (§8.7): a rescan holds no path locks, so an overwrite or a migration commits while it walks, and a whole-row write would stamp this walk's `partition_id`, `holder_node_id` and `provider_ref` over the writer that moved the blob, re-pointing a live blob at an object that writer abandoned (which a later purge of that row's trashed node would then delete). A blob that moved is counted `skipped` and logged with its id alone. The cancel flag is polled between objects and again just before each checkpoint (polled before it, so the walk stops one object earlier; the checkpoint's own write is narrow, §8.9, which is what makes a cancel landing inside that window harmless); the checkpoint is written every 500 objects and followed by `ResetTracking`. It is `{ startedAt, lastPath, soFar }`, where `lastPath` is a DIAGNOSTIC rather than a cursor — `ListAsync` has no resume point, so a resumed run re-walks from the top and its counts start again with it. `startedAt` is the one thing carried across, because it is what phase 2 measures against.

(2) `IBlobRepository.MarkUnseenMissingAsync(partitionId, startedAt)` — one narrow UPDATE over the blobs the walk never stamped: `created_at < startedAt` **and** (`last_verified_at < startedAt` or null). The `created_at` clause is what makes the sweep safe against a live system — a rescan holds no path locks, so uploads commit while it walks, and a blob committed after the walk's listing was taken has a null `last_verified_at` and was never in the walk's reach; flagging it would hide a just-uploaded file under `adoptMissingAsDeleted` and let the next rescan import its object as a second node and blob. With `adoptMissingAsDeleted`, the LIVE nodes of exactly that set (same `created_at` condition) become `NodeState.Missing`; the blob rows keep `missing` either way.

(3) `used_bytes = SumSizeByPartitionAsync`, applied as one `AdjustUsedBytesAsync` delta and logged at Warning with both figures when it moved.

An import's SHA-256 and MD5 come from the listing when it reports both, else from exactly one streaming read that computes both (the MD5 is the ETag). The job result is `{ imported, missing, mismatched, conflicts, staleTemporaries, trashRebuilt, skipped, matched }`; one `upload-cleanup` job is enqueued when `staleTemporaries > 0` (a `JobConflictException` there means one is already active, which is the same work). **Rescan never deletes** — no index row and no provider object; the conflict path MOVES an object, and the temporaries are handed to the job FS §7 does allow to discard them.

### 8.9 JobRunner

`JobsHostedService` (a `BackgroundService`) owns only the timing: `RecoverAfterRestartAsync`, then
`while (!ct.IsCancellationRequested) { await scheduler.RunOnceAsync(clock.UtcNow, ct); await dispatcher.RunOnceAsync(ct); await signal.WaitAsync(1s, ct); }`.
`JobSignal` is a coalescing wake-up raised by `JobService.EnqueueAsync`, so a job enqueued in this process
starts immediately rather than at the next poll; a missed signal costs latency, never correctness.

Every decision lives in `Psps.Core.Jobs.JobDispatcher`, which is therefore testable without a host.
`RunOnceAsync` reads the active set (`queued` + `running`, oldest first) once and starts as many queued jobs
as the rules allow: the global `jobs.maxConcurrent` cap (default 4); per-partition exclusivity via
`partition_ids_json` (a job whose declared partitions overlap a running job's waits; an empty list means "no
partition I/O" and is never held back); and the singleton kinds (`trash-purge`, `upload-cleanup`, `drain`,
`rebalance`, `scrub`, `index-snapshot` — `JobKinds.Singletons`), of which at most one may be queued or
running. Path locks (`locked_prefixes_json`) are **not** enforced here: the write path enforces them (§8.2).

**Scopes.** `Psps.Core` must not reference a DI container, so the dispatcher takes a `Func<IJobScope>`;
`IJobScope` exposes an `IJobRepository` and resolves the `IJobHandler` for a kind. The server implements it as
`ServiceProviderJobScope` over `IServiceScopeFactory`. Each RUNNING job gets one scope for its whole run, so a
handler never shares a DbContext with the poll loop or with another job. The dispatcher's own repository is
`ScopedJobRepository`, a singleton that opens and closes a scope per call — the runner outlives every request
and must not hold a connection between polls.

**Handlers.** Each kind implements `IJobHandler { string Kind; Task RunAsync(JobContext ctx, CancellationToken ct); }`
and is registered in DI as `IJobHandler`. `JobContext` gives the handler `Params<T>()`, `Checkpoint<T>()`,
`CheckpointAsync(state, progress)` (one row write for both), `ProgressAsync(progress)`, `SetResult<T>(result)`,
`Now`, and `IsCancelRequestedAsync()`, which re-reads the row. Cancellation is a flag (`cancel_requested`), polled between
items: a queued job is cancelled on the spot by `JobService.CancelAsync`, a running one is asked and stops when
the handler next looks, throwing `OperationCanceledException`.

**A checkpoint writes two columns, not a row.** `CheckpointAsync` and `ProgressAsync` go through
`IJobRepository.UpdateProgressAsync(id, progressJson, checkpointJson)`, which is a narrow
`UPDATE jobs SET progress_json = …, checkpoint_json = … WHERE id = …` around the change tracker. A whole-row
`UpdateAsync` from a handler would be a lost update: `cancel_requested` is set from another scope while the
handler works, and writing the handler's snapshot back would stamp it to false again — so a cancel landing
between a handler's poll and its checkpoint would simply vanish, and the job would run to the end. Handlers
still poll the flag just before checkpointing, because it stops the work one item earlier, but the narrow
write is what makes the window harmless. The terminal write is the dispatcher's conditional
`running → succeeded` transition, which touches only `status`, `finished_at` and `result_json` for the same
reason.

**Terminal states.** Handler returns → `succeeded` (+ `finished_at`, + `result_json` from the handler's last
`SetResult`, all three in one conditional `running → succeeded` write, so the terminal write never stamps a
stale snapshot over the progress and checkpoint the handler has been writing all along). `OperationCanceledException` **with**
`cancel_requested` → `cancelled`; without it (a host shutdown) the row is deliberately left `running`, so
startup recovery re-queues it. Any other exception → `failed` with `error` = the exception MESSAGE only (no
stack, which belongs in the log). There is no automatic retry except for `index-snapshot`/`trash-purge`/
`health-check`, which are re-scheduled.

**Startup recovery.** `RecoverAfterRestartAsync` sets every row left `running` by a crash back to `queued`,
keeping `checkpoint_json`, so the job resumes from its last checkpoint rather than restarting. A `job`
reservation survives startup reconciliation exactly while its owning job is `queued` or `running` (§3.3), and
recovery runs after that reconciliation for that reason.

**API.** `GET /v1/jobs`, `GET /v1/jobs/{id}` (ro), `POST /v1/jobs/{id}/cancel` and
`POST /v1/jobs/{id}/requeue` (admin); `psps jobs list|show|cancel|requeue|watch`.

**Requeue.** `JobService.RequeueAsync(id)` is FS §16's "the way to finish an unfinished folder job", made an
operation. It is a CONDITIONAL `failed|cancelled → queued` transition that keeps `checkpoint_json` — that is
the whole point — and clears `error`, `finished_at` and `cancel_requested`; any other status is a
`ConflictException`, and the `JobKinds.Singletons` rule is re-applied before the transition, because whether a
kind may have two active jobs is a property of the KIND and not of one request. The endpoint answers `202`
with the queued row and `Location: /v1/jobs/{id}`, like every other endpoint that starts a job.

**Scheduler.** `Psps.Core.Jobs.SchedulerService` evaluates the cron settings with the `Cronos` package
(standard five-field crontab syntax, no seconds column) and enqueues the scheduled ENTRIES. An entry is
`(Entry, Kind, Schedule, Params)` and is not the same thing as a kind — two entries can enqueue the same kind
with different parameters — so the last-tick baseline and the "bad cron" warning are keyed by `Entry`. Keying
them by kind would let whichever entry is evaluated first consume the other's occurrence, and the second would
silently never run. `Params` is read at tick time, so a `PATCH /v1/config` takes effect on the next
occurrence. The entries today:

| Entry | Kind | Schedule setting (default) | Params |
|---|---|---|---|
| `trash-purge` | `trash-purge` | `trash.purgeSchedule` (`0 4 * * *`) | none |
| `upload-cleanup` | `upload-cleanup` | `upload.cleanupSchedule` (`*/10 * * * *`) | none |
| `scrub-metadata` | `scrub` | `integrity.metadataScrubSchedule` (`0 3 * * 0`) | `ScrubParams("metadata", null, null)` |
| `scrub-full` | `scrub` | `integrity.fullScrubSchedule` (`0 4 * * 0`) | `ScrubParams("full", null, integrity.fullScrubSamplePercent)` |
| `index-snapshot` | `index-snapshot` | `index.snapshotSchedule` (`0 3 * * *`) | none |

`health-check` joins the list as its handler lands. `RunOnceAsync(now, ct)` is called on every pass of the runner loop, so an
occurrence is noticed within a second and the job it enqueues is dispatched by the same pass. Cronos is the
one third-party package `Psps.Core` takes beyond the logging abstractions: it is a dependency-free parser, not
a framework or a provider SDK, and *when* a sweep runs is a domain decision.

The last-tick baseline is PERSISTED, one value per ENTRY, in the `settings` table under
`scheduler.lastTick.<entry>` (`Psps.Core.Jobs.ISchedulerBaselineStore`; `SettingsSchedulerBaselineStore` over
`ISettingsRepository`, reached from the singleton scheduler through the server's
`ScopedSchedulerBaselineStore`, a scope per call). Those keys are deliberately NOT in `SettingsCatalog`, so
the configuration provider ignores them and `GET /v1/config` never renders them: the scheduler's bookkeeping
is not an operator setting. The store is read at most once per entry per process — the restart is what it
exists for — and written after every claimed boundary, and on the first tick of an entry that has no stored
value at all.

That closes the M6 gap: with an in-memory baseline alone, a server that was down across its nightly 04:00
sweep re-established the baseline from `now` on its first tick and never ran that sweep. It now runs it on the
first tick back — and still exactly ONCE, however many boundaries the downtime crossed, because claiming
moves the baseline to `now` rather than to the boundary it claimed. That is right for housekeeping sweeps,
where one run does the work of all the skipped ones. An entry with no stored baseline (a first start, a newly
added entry, a hand-edited row that will not parse) takes it from the current tick and claims nothing; a store
that cannot be read or written is logged at Warning and the entry falls back to the in-memory baseline, because
nothing the tick does may take the runner loop down. Every scheduled kind is a `JobKinds.Singletons` kind, so
an occurrence arriving while the previous run is still queued or running is dropped (`JobConflictException`)
rather than queued behind it, and the baseline advances either way — a suppressed occurrence is skipped, never
retried a second later. `SchedulerService` is a
singleton that more than one caller can tick, so the baseline claim (read, compare, write) is taken under a
lock and exactly one caller per kind per boundary enqueues; the enqueue itself stays outside it.

Scheduled jobs declare no partitions and no locked prefixes, because they select temporaries and trashed
rows only. That is **not** the same as never conflicting with a folder job: purging a trashed HOLDER whose
blob still has a live reference promotes the object onto that live node's PATH (§8.3), which a `folder-move`
may be rewriting. `BlobService.PromoteAsync` therefore takes `EnsureNotLockedAsync` on the target path before
it moves anything; the bulk sweep catches the `JobConflictException`, logs at Information and leaves that
entry for the next sweep (reported as `TrashPurgeSummary.Skipped`, and as the gap between `done` and `total`
in the job's progress), while a single `TrashService.PurgeAsync` surfaces the 409 to the client that asked
for it by name. A cron expression that cannot be parsed is logged once per distinct bad value and that kind is
skipped; nothing the tick does is allowed to take the runner loop down. `SettingsCatalog` validates every
cron setting on write (`PATCH /v1/config` → 400 `Validation`), so a broken schedule is refused at the API
rather than discovered by a background loop.

Both M6 handlers are thin. `trash-purge` calls `TrashService.PurgeExpiredAsync` (paging, per-entry isolation
and the `trash.retention` lookup all live there) and reports `done/total` once, at the end. `upload-cleanup`
sweeps three things in order: expired sessions (`UploadSessionService.CleanupExpiredAsync`), part-buffer
directories whose `uploads` row is gone (`PartBufferService.CleanOrphansAsync`), and then, per partition via
`ListAsync(root, recursive: true)`, any `.psps-upload-*` object whose mtime is older than `upload.sessionTtl`
and which no `uploads` row's `temp_path` claims. That walk is the job's only new provider read, and its
deletes go through the same "discard an upload temporary" path as every other discard (FS §7); an object whose
provider reports no mtime is left alone, because "unknown age" is not "old". A partition whose provider is
unreachable is logged and skipped, and the other partitions are still swept. This job replaces M3's
`UploadCleanupService`, a `BackgroundService` whose timer did the first two sweeps outside the job table,
where nothing could see, cancel or reschedule them.

---

## 9. Security

### 9.1 Secrets at rest

`master.key` in `dataDir` (32 random bytes, `0600`, generated on first start unless `PSPS_MASTER_KEY` env is set — hex or base64). `ISecretProtector` = AES-256-GCM with random 96-bit nonce; ciphertext stored as `enc:v1:<base64 nonce||ct||tag>`. Applied to every `config_json` field the adapter's `ConfigSchema` marks `"x-secret": true`, and to `s3_credentials.secret_encrypted`. `schema_meta.master_key_fingerprint` = SHA-256(key)[:16] hex to detect a mismatched key on restore. A mismatch fails startup (`StartupInitializer`: "master key does not match the index"), so losing `master.key` loses the index with it: the server will not start against that index under a new key, and there is no re-keying. The files themselves survive on the providers (stored as-is, ADR-0002/0009) and can be imported into a fresh index by re-adding each partition (FS §4.4); partitions' credentials, keys, S3 credentials, shares and trash have to be recreated.

An in-flight OAuth flow is the one secret that is deliberately **not** at rest: `OAuthStateStore` keeps the pending `clientId`/`clientSecret` in process memory for the ten minutes a `state` is valid and nowhere else (§7.3, ADR-0020). What the flow produces — the refresh token, and the client secret if the partition carries its own — is written through the same `ConfigSchema` secret-field encryption as every other provider credential. Neither the code, the secret nor a token is ever put in a message template or returned by the API.

A refresh token the provider **rotates** (Entra on every refresh, §7.4) is written back the same way (ADR-0026): `RefreshTokenSource` hands it to its `onRotated` callback inside the refresh's single-flight section, so rotations are delivered in order; the adapter factory wires that to `PartitionConfig.PersistSecret("refreshToken", …)`, which `AdapterRegistry` supplies and `PartitionService.PersistSecretAsync` implements — encrypt, then `IPartitionRepository.UpdateConfigFieldAsync` rewrites that one field with a single `json_set` UPDATE. Only fields the schema marks secret are accepted, and the write deliberately leaves `updated_at` alone, so the registry keeps the adapter that already holds the new token instead of rebuilding it. A retired adapter (superseded by an edit or a reauth, or its partition removed) does not write back. The write-back is best-effort: a failure is logged at Warning with the partition id and field name, never the value, and never fails the provider call that obtained the token. A rotation during `PartitionService.AddAsync`'s pre-flight, before any row exists, is captured and becomes the value the row is created with.

### 9.2 API keys

Bearer parsing → lookup by `prefix` → `CryptographicOperations.FixedTimeEquals(SHA256(token), hash)` → scope → `ClaimsPrincipal` with `scope` claim. Authorization policies `ro`, `rw`, `admin` (hierarchical). `last_used_at` updated at most once per minute per key.

### 9.3 SigV4 (S3 surface)

Implemented in `Psps.Server.Api.S3.Auth.SigV4Verifier`, no external dependency:

- Parse `Authorization: AWS4-HMAC-SHA256 Credential=<akid>/<date>/<region>/s3/aws4_request, SignedHeaders=…, Signature=…` or query params `X-Amz-Algorithm…X-Amz-Signature` (presigned; check `X-Amz-Expires`).
- Canonical request per AWS spec: method, canonical URI (URI-encode each path segment, S3 style: do **not** double-encode), canonical query (sorted, encoded), canonical headers (lowercase, trimmed, sorted), signed headers, payload hash (`x-amz-content-sha256`: literal hash, `UNSIGNED-PAYLOAD`, or `STREAMING-AWS4-HMAC-SHA256-PAYLOAD`).
- Accept any region string; require service `s3`; clock skew ≤ 15 min on `x-amz-date`/`Date`.
- **aws-chunked** streaming payloads (`STREAMING-AWS4-HMAC-SHA256-PAYLOAD`, and `STREAMING-UNSIGNED-PAYLOAD-TRAILER` used by newer SDKs) are decoded by an `AwsChunkedDecoderStream` that verifies each chunk signature (or trailer checksum) and exposes the decoded body; `x-amz-decoded-content-length` is the real length. This is required for AWS CLI/SDK `PutObject` compatibility and is part of M5, not optional.
- Virtual-hosted-style detection: if `Host` ends with `.{s3.virtualHostBase}`, strip the bucket from the host and prepend to the path before canonicalisation (the canonical URI is the path as sent).
- Unit tests use the AWS SigV4 test-suite vectors plus recorded requests from rclone, aws-cli and the .NET SDK.

### 9.4 Hardening

- Share endpoint: rate limit per IP (`share.rateLimitPerMinute`) and per token (`share.tokenRateLimitPerMinute`, 10/min) via `Microsoft.AspNetCore.RateLimiting`; failed password attempts counted per token, lock 15 min after 10.
  **As built** (`ShareRateLimiting`): one GLOBAL `PartitionedRateLimiter.CreateChained(perAddress, perToken)`, both fixed windows of one minute with no queue, so a request needs a permit from its address's budget AND the token's. Both partitioners answer `GetNoLimiter` unless the chosen endpoint carries `ShareRouteMarker` — endpoint metadata, never a path prefix — so the REST and S3 surfaces cost one metadata lookup and are never limited. The per-token partition is keyed by the token's SHA-256, not the token: that table outlives the request. `UseRateLimiter` sits between `UseRouting` (which supplies both the marker and the `{token}` route value) and `UseAuthentication` (so a flood is refused before it costs an index read). The rejection is written by `OnRejected`, not thrown, so it goes through the shared `ErrorEnvelope` writer with `Retry-After` from the lease's metadata and the share headers applied by hand — an endpoint filter never runs for a request that was refused before the endpoint.
  The per-token limit is configurable, and not the flat 10 it reads as above, for one reason: the lockout trips on the tenth failure, which at 10/min is the last request the window allows, so the lockout's own `429` would only ever be observable in the NEXT minute. The default is 10 either way.
  The lockout itself is `ShareLockout`, in memory and process-wide (§8.5) — not a table, because it defends against online guessing and a row per wrong password would hand an anonymous endpoint a write amplifier.
- Request size limits: REST single-shot and part uploads unlimited body (streamed) but `Content-Length` required; JSON bodies ≤ 1 MiB; S3 `PutObject` ≤ 5 GiB single request (`EntityTooLarge`).
- Path validation before any DB or adapter call; `VirtualPath.Parse` is the only constructor.
- Forwarded headers processed only when `RemoteIpAddress ∈ server.trustedProxies`.
  **Consequence for the share limiter.** `ShareRateLimiting`'s per-IP partition keys on `Connection.RemoteIpAddress`, and `UseForwardedHeaders` is wired only when `Server:TrustedProxies` is non-empty. The shipped deployment story is ps-ps behind Caddy, so with that list left empty every `/s/{token}` request keys to the proxy's address and `share.rateLimitPerMinute` degrades from a per-client budget to **one global budget for all share traffic** — one downloader can then `429` everyone else. The per-token limit is unaffected. `StartupInitializer` logs one Warning when `server.publicUrl` is set (the configuration that says clients do not reach the server directly) while `server.trustedProxies` is empty, because a security control that degrades in silence is worth a line in the log the operator already reads.
- Logs: Serilog with a destructuring policy that redacts any property named like `*secret*`, `*token*`, `*key*`, `authorization`.
  A second enricher (`RequestPathRedactionEnricher`) redacts by VALUE rather than by name, for the one credential that is not a property of its own: a share token travels in the URL path, so every event written during a `/s/{token}` request would otherwise carry it in `RequestPath`. Not just Serilog's request-completion line — ASP.NET Core opens a logging scope per request carrying `RequestId` and `RequestPath`, and `Enrich.FromLogContext` attaches it to everything written while the request is in flight, so sanitising the request logger's own properties would fix one line and leave the rest. Any `RequestPath` under `/s/` is rewritten to the literal `/s/{token}`, which also drops any query string and so keeps a password sent as `?p=` out of the log whatever `IncludeQueryInRequestPath` is set to. The share itself stays identifiable in the log by its id, which is what `ShareService` and `SharePublicEndpoints` log.
- Security headers on share responses: `X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox`, `Content-Disposition: attachment` always (never render in-browser). The first two are put on by `ShareResponseHeadersFilter` through `Response.OnStarting` rather than set outright, because `UseExceptionHandler` calls `Response.Clear()` before `PspsExceptionHandler` writes: a callback registered on the response feature survives that, so the `401`, `404`, `416`, `429` and `503` carry them as surely as the `200`. The same callback adds `WWW-Authenticate: Bearer realm="psps-share"` to a `401`, for the same reason — that answer is thrown, not returned.
- CI: `dotnet list package --vulnerable`, CodeQL or Semgrep default rules.

---

## 10. HTTP layer

### 10.1 REST (`/v1`)

Minimal APIs grouped per feature (`MapFilesEndpoints`, `MapUploadsEndpoints`, `MapShareEndpoints`, …) with `TypedResults`. Request DTOs are records validated with `System.ComponentModel.DataAnnotations` + a tiny validator filter. Errors: an `IExceptionHandler` maps Core exceptions to the FS §15 envelope; unknown exceptions → `500 Internal` with request id and full log. `X-Request-Id` middleware first in pipeline. OpenAPI document generated (`Microsoft.AspNetCore.OpenApi`) and served at `/openapi/v1.json` for the client generator and for the user.

`/v1/shares` (`ShareEndpoints`) is an ordinary `rw` group. The one route that is not is `GET|HEAD /s/{token}` (`SharePublicEndpoints`): `AllowAnonymous`, carrying `ShareRouteMarker` and `ShareResponseHeadersFilter`, mapped with the other routes and therefore before the S3 catch-all — which is why `s` is a reserved volume name (§10.2). It streams through the same `ContentStreaming` helpers `GET /v1/files/content` uses (conditional → range → headers → `HEAD` → open → count the download → copy), so ranges, conditionals and `Content-Length`-before-the-first-byte cannot drift between the authenticated and the public download. The one header difference is deliberate: `SetContentHeaders(…, includePspsHeaders: false)` on this route, so no `X-Psps-Partition` and no `X-Psps-Sha256` reach an anonymous caller (FS §10) — the flat rule "the share route emits no `X-Psps-*` header" is easier to keep true than an exception for the milder of the two. A `PartitionUnavailableException` raised under it is re-thrown with the message `storage unavailable`, the original (which names the partition) going to the log against the request id: the `503` is honest that the backend is down and silent about what the backend is (FS §10).

### 10.2 S3 (`/` for path-style, host-based for virtual-hosted)

A single `S3Router` endpoint catches `/{bucket?}/{**key}` after the REST and share routes (they take precedence; bucket names cannot be `v1`, `s`, `healthz`, `readyz`, `metrics`, `openapi` — reserved and rejected by `CreateBucket`). Dispatches on method + query keys (`?uploads`, `?uploadId=`, `?partNumber=`, `?delete`, `?location`, `?versioning`, `?acl`, `?tagging`, `?list-type=2`). Responses are XML written with `XmlWriter` (no serialiser reflection) using the exact element names/namespaces S3 uses (`http://s3.amazonaws.com/doc/2006-03-01/`). Response headers always: `x-amz-request-id`, `x-amz-id-2`, `Date`, `Server: psps`.

`MapS3Endpoints` maps two `AllowAnonymous` endpoints — `/{bucket}/{**key}` and `/` — last of all, so every REST and share route wins on the paths it defines and anything they do not claim is an S3 request. Both carry an `S3RouteMarker` in their endpoint metadata: that, not a path prefix, is how anything downstream tells an S3 request from a REST one. Authentication is SigV4 inside `S3Router` (`AllowAnonymous` keeps `UseAuthorization` and its JSON `ForbiddenResultHandler` off the S3 path entirely), and the canonical URI is the path portion of `IHttpRequestFeature.RawTarget`, verbatim — never `HttpRequest.Path.Value`, which the host has already percent-decoded.

The S3 surface has its **own error writer**: `S3Router.HandleAsync` wraps everything in one try/catch, maps through `S3ErrorMapper` and writes an `<Error>` XML body, so `PspsExceptionHandler`'s FS §15 JSON envelope is never reached on an S3 route. `SignatureDoesNotMatch` bodies additionally carry `<AWSAccessKeyId>`, `<SignatureProvided>`, `<StringToSign>`, `<StringToSignBytes>` and `<CanonicalRequest>` — never the secret. A 503 carries `Retry-After: 1`; a HEAD carries the status and the headers and no body at all. Every mapped error is logged before it is written — at Error with its exception for 5xx, at Warning otherwise, naming the operation and the bucket but never the key — because the client's copy of the answer can be lost: a failure raised after the response has started can only be reported by resetting the connection, and a client that has already gone away is not answered at all.

Scope (DS §9.2) is per operation, checked after verification and before dispatch: `ListBuckets`, `HeadBucket`, `GetBucketLocation`, `GetBucketVersioning`, `Get*Acl`, `Get*Tagging`, `ListObjects`, `ListObjectsV2`, `ListMultipartUploads`, `ListParts`, `GetObject` and `HeadObject` need `ro`; every other operation needs `rw`. Operations psps does not implement are still resolved by name and scope-checked, then answer `501 NotImplemented`. Ruling: a bucket name the path rules can never hold (`v1`, `Bad_Name`) is *unaddressable*, so every operation but `CreateBucket` answers `NoSuchBucket` for it — which is also why `/v1/<anything>` with no REST route behind it comes out as S3 XML. `CreateBucket` is the one request that asks for a name, so there it is `InvalidBucketName`. Serilog's diagnostic context is enriched with `S3Op` and `S3Bucket` (never the key, which is user data).

Virtual-hosted-style addressing is on when `s3.virtualHostBase` is set, read per request from `IPspsSettings`: a `Host` of `<label>.<base>` makes `<label>` the bucket and the whole path the key. A dotted label, or the base itself, addresses no bucket and falls back to path style.

ETag quoting, `Last-Modified` in RFC 1123, `Content-Type` default `binary/octet-stream`, `ListObjectsV2` `EncodingType=url` support, `MaxKeys` ≤ 1000, `ContinuationToken` = our cursor. `KeyCount`, `IsTruncated`, `Prefix`, `Delimiter`, `StartAfter` all honoured.

Object metadata (`S3Metadata`) is `x-amz-meta-*` in both directions: header names are case-insensitive on the wire and stored lower-cased in `nodes.user_meta_json`, capped at 2 KiB over the whole set — keys and values together, refused as `MetadataTooLarge` before a byte of the body is read. `x-amz-meta-mtime` is rclone's "seconds[.fraction]" (RFC 3339 also accepted) and both sets `nodes.mtime` and stays in the set, because rclone compares what it reads back with what it wrote; a value nobody can parse is kept and echoed but does not move the node's clock. Keys beginning `psps-` are ours — the `psps-partition` placement hint (FS §14.3) and the object tags in `psps-tags` — and are stored like any other entry but never echoed as `x-amz-meta-*`. They count against the 2 KiB like any other entry too, so the cap is re-checked over the FINAL set once a request's `x-amz-tagging` has been folded in (`S3Tags.WithRequestTags`, `MetadataTooLarge`) and again when `PutObjectTagging` merges a tag set into what the node already holds (`InvalidTag`).

`PutObject` streams the body straight into `UploadService.PutAsync`; nothing is buffered. `x-amz-checksum-sha256` (base64) becomes `PutRequest.ExpectedSha256` in hex, so Core verifies it against the bytes that actually arrived and a mismatch is `BadDigest`; it is echoed on the response only when it was given and verified. `Content-MD5` (base64) becomes `PutRequest.ExpectedMd5` in hex the same way and is verified **before** the commit, against the MD5 the hashing stream computed on the way in (DS §6.1) — so a mismatch is `BadDigest` with nothing written and, on an overwrite, the previous content still in place. Neither digest is ever re-derived by a second pass over the body. A hex `x-amz-content-sha256` is not re-verified against the body (SigV4 covers the request, not the payload). A zero-byte key ending in `/` is a directory marker and creates a folder node instead (FS §14.1). Every object write first confirms the bucket exists, because otherwise `EnsureFolderAsync` would create the volume on its way to creating the key's parents and `NoSuchBucket` would never be answered.

Conditionals (`S3Conditional`) follow RFC 7232 §6 on `GetObject`/`HeadObject`: an entity-tag condition is evaluated and the date beside it ignored, so `If-Match` beats `If-Unmodified-Since` and `If-None-Match` beats `If-Modified-Since`; dates compare at second resolution and an unparseable one is ignored. The `x-amz-copy-source-if-*` variants are the same four conditions, except that a copy has no 304 to offer, so every one that does not hold is a 412. `CopyObject` with `x-amz-metadata-directive: REPLACE` finishes with `NamespaceService.UpdateMetaAsync` — one index-only transaction over the destination node's content type, mtime and metadata — and a copy of an object **onto itself** is nothing but that update, since the bytes at the provider are already right; the same call carries the source's metadata over for the default `COPY` directive, which `NamespaceService.CopyAsync` does not do on its own. A self-copy without `REPLACE` is S3's `InvalidRequest`.

Listing itself is `S3KeyLister` (`Psps.Core.Services.S3Listing`), served entirely from the index: it merges a file stream and a folder stream of the §4 range query in key order, and when a key holds the delimiter past the prefix it folds that subtree into one common prefix and RESTARTS both streams just beyond it — so a folded folder costs one query, not one row per object under it, however deep it is. Pages are fetched `MaxKeys + 1` at a time so truncation is known without a second round trip, and each page resolves its blobs with a single `IBlobRepository.GetByIdsAsync`. Explicit folder nodes come back as zero-byte keys ending in `/` only for `list-type=2` without a delimiter (FS §14.1). The continuation token is base64url of the last emitted key or common prefix; keys are compared by Unicode scalar value, which is the UTF-8 byte order SQLite's `BINARY` collation uses (and which `string.CompareOrdinal` is not, above the BMP).

`ListHandlers` is the HTTP half of both listings. It stats the bucket before it lists anything — the lister answers an unknown bucket the same way it answers an empty one, so the 404 `NoSuchBucket` a client needs would otherwise come back as `200 <ListBucketResult/>`. `max-keys` absent is 1000, larger is clamped to 1000 (and the clamped value is what the response echoes), `0` is a legal request for nothing at all and is never truncated, and a negative or unparseable value is `InvalidArgument`. `encoding-type=url` percent-encodes every key, prefix, delimiter and marker in the body, so a listing of keys holding characters XML cannot carry is still parseable; the `EncodingType` element says so, and the AWS SDK hands the encoded value through to its caller rather than undoing it. v2 carries `KeyCount`, echoes `ContinuationToken`/`StartAfter` and returns `NextContinuationToken` (base64url of the lister's next start-after key) when truncated; a token that does not decode is `InvalidArgument`, never a silently short listing. v1 carries `Marker` (empty when unsent) and `NextMarker` — the last key or common prefix emitted — has no `KeyCount`, and never lists folder markers.

### 10.3 Streaming correctness

- Uploads: disable request body buffering (`IHttpMaxRequestBodySizeFeature.MaxRequestBodySize = null`, `MinRequestBodyDataRate` relaxed for slow clients).
- Downloads: `Response.Headers.ContentLength` set before the first write; `Response.BodyWriter`/`CopyToAsync` with `HttpContext.RequestAborted`.
- Kestrel `AllowSynchronousIO=false`; every adapter stream must be truly async.

---

## 11. CLI (Psps.Cli)

System.CommandLine with a `RootCommand` mirroring FS §17. Shared `PspsClient` (generated or hand-written from the OpenAPI document — hand-written is fine; ~40 methods). Progress with `Spectre.Console` progress bars (*agent's choice*: keep it optional/dependency-light). `cp` chooses single-shot vs resumable by size; resumable state (uploadId, path, size, sha256) is persisted in `~/.cache/psps/uploads.json` so a re-run of the same `cp` resumes. `sync` computes local SHA-256 lazily (size+mtime first, hash only when needed) and uses `POST /v1/files/link` to skip transfers whose hash already exists remotely. `partition add` for OAuth providers hosts the loopback redirect listener; the CLI links the adapter assemblies to run OAuth flows and `index restore` locally. `serve` calls `Psps.Server.Program.RunAsync(args)`.

Exit codes: 0 ok, 1 generic, 2 usage, 3 not found, 4 conflict, 5 insufficient storage, 6 auth, 7 provider error.

---

## 12. Configuration and deployment

- `IConfiguration` from env (`PSPS_` prefix, `__` separator), `appsettings.json` in `dataDir`, then `settings` table overrides for runtime-tunables (`IOptionsMonitor` refreshed on `PATCH /v1/config`).
- Docker image: `mcr.microsoft.com/dotnet/aspnet:10.0` runtime, non-root user, `/data` volume, `EXPOSE 8080`, healthcheck `curl -f localhost:8080/healthz`.
- `docker-compose.yml`: `psps` + `caddy` (auto-TLS from `PSPS_PUBLIC_HOST`), plus a `dev` profile with `minio` and two `localfs` volumes pre-registered via `PSPS_SEED_PARTITIONS` JSON for zero-setup local development.
- `Caddyfile` reverse-proxies `https://{host}` and `https://*.{host}` (wildcard for virtual-hosted S3 requires DNS challenge — documented as optional; path-style works without it) to `psps:8080`, with `request_body { max_size 0 }` and streaming (`flush_interval -1`).

**As built** (M11.5, `deploy/`, ADR-0027):

- `docker-compose.yml` has two server services from one image definition (`ghcr.io/${PSPS_IMAGE_OWNER:-lockerbill}/psps:${PSPS_VERSION:-latest}`, `build: ..` with `deploy/Dockerfile`): `psps` in profile `prod` (volume `psps-data`, no published port) and `psps-dev` in profile `dev` (its own volume `psps-dev-data`, `PSPS_SEED_PARTITIONS`, `depends_on: minio-init: service_completed_successfully`, and `127.0.0.1:8080` published with `server.allowInsecure=true` for host-side tooling). Compose cannot give one service extra settings per profile, so the profile picks the service; both carry the network alias `psps`, so the Caddyfile names one upstream. `.env.example` sets `COMPOSE_PROFILES=prod`, which makes a plain `docker compose up -d` on a VPS start the production service; `--profile dev` overrides it.
- Network `psps-net` is dual stack: IPv4 `172.30.0.0/24` with dynamic addresses confined to `ip_range 172.30.0.128/25`, and the ULA `fd7e:5d1a:9c3b::/64` with dynamic addresses confined to `fd7e:5d1a:9c3b:0:8000::/65`, so Caddy's fixed `172.30.0.2` / `fd7e:5d1a:9c3b::2` can never be taken by a container that started first; those are `server.trustedProxies[0]` and `[1]`. IPv6 is there so an IPv6 client reaches Caddy as itself (Docker Engine 27.0+, ip6tables NAT); on an IPv4-only network Docker hands inbound IPv6 to Caddy from the gateway, and every IPv6 client would share one per-IP share budget. The server keeps listening on `0.0.0.0`: a `[::]` listener sees the IPv4 hop as `::ffff:172.30.0.2`, which `server.trustedProxies` does not match. Every address is overridable (`PSPS_NET_SUBNET[6]`, `PSPS_NET_IP_RANGE[6]`, `PSPS_PROXY_IP[6]`), as are Caddy's host ports (`PSPS_HTTP_PORT`, `PSPS_HTTPS_PORT`); the lines marked `# IPv6` drop out for an IPv4-only host (`deploy/README.md`).
- Both server services override only the timing of the image's healthcheck (`/healthz`, `start_interval: 2s`) so `docker compose up --wait` returns in seconds; Caddy is healthchecked on its admin endpoint.
- The dev profile's S3 is MinIO from `pgsty/minio` / `pgsty/mc` (pinned release tags), because `minio/minio` and `minio/mc` are no longer published on Docker Hub; `PSPS_DEV_MINIO_IMAGE` / `PSPS_DEV_MC_IMAGE` override them.
- The `Caddyfile` serves `{$PSPS_PUBLIC_HOST}` (Caddy's internal CA for `localhost`), adds `Strict-Transport-Security`, and answers `/metrics` with `404` at the proxy unless `PSPS_EXPOSE_METRICS` is non-empty (an `expression` matcher on `{env.PSPS_EXPOSE_METRICS}`). The wildcard block ships commented out, with its DNS-challenge requirement.
- Seeding is `StartupInitializer.SeedPartitionsAsync`, right after the bootstrap admin key: `SeedPartitions.Parse` (Core; strict; errors name index and property only) then `PartitionService.AddAsync` for each name not yet present. An existing name is skipped with one Information line; a refused create throws, naming the seed, so readiness is never set (FS §18).
- `deploy/README.md` is the VPS runbook. CI's `compose-smoke` job brings the dev profile up and checks health through Caddy, the three seeded partitions, a PUT/GET through the MinIO partition, `/metrics` closed at the proxy, and a restart that changes nothing.

---

## 13. Observability

- Serilog JSON to stdout; request logging with method, route, status, bytes, duration, request id, api key prefix (never the key).
- `prometheus-net`: `psps_requests_total{api,route,status}`, `psps_transfer_bytes_total{direction,partition}`, `psps_provider_requests_total{provider,partition,outcome}`, `psps_partition_free_bytes{partition}`, `psps_jobs{kind,status}`, `psps_upload_sessions_active`, `psps_part_buffer_bytes`.
- `GET /v1/status` is the human view of the same numbers.
- OpenTelemetry tracing *(optional, agent's choice)* with `ActivitySource` per service; no exporter configured by default.

---

## 14. Testing strategy

| Layer | What | Tooling |
|---|---|---|
| Unit (`Psps.Core.Tests`) | `VirtualPath` parsing/normalisation edge cases; `PlacementEngine` against tabular scenarios (rules, tags, headroom, unknown size, override, exclude); dedup canonical-promotion state machine with a fake adapter; SigV4 canonicalisation vectors; aws-chunked decoder; QuickXor/Dropbox hash vectors; glob → regex. | xunit, FluentAssertions |
| Adapter contract (`Psps.Adapters.Contract`) | Abstract `StorageAdapterContractTests` with ~40 tests: put/stat/list/read/range/move/copy/delete/folders/unicode names/concurrent mkdir/resumable begin-write-serialize-resume-complete/abort/quota/error mapping (404 → NotFound). Concrete runs: LocalFs (temp dir), S3 (Testcontainers MinIO). | xunit, Testcontainers |
| Live (`Psps.Adapters.Live`) | Same contract suite against real Drive/R2/AWS/B2/OneDrive/Dropbox when `PSPS_LIVE_<PROVIDER>_CONFIG` env is set. Run manually before releases. | — |
| Integration (`Psps.Server.Tests`) | `WebApplicationFactory` with a temp `dataDir` and 3 LocalFs partitions; every FS §20 acceptance scenario that doesn't need a real provider, executed via `Psps.Client`; restart-resume tests by disposing and recreating the factory over the same `dataDir`. | xunit |
| S3 conformance (`Psps.S3Conformance`) | Starts the server on `0.0.0.0` with three LocalFs partitions and an `rw` S3 credential, then runs `rclone` (`mkdir`, `sync` twice, `check`, `lsl`, `copy`, `delete`, `purge`, `lsd`) and `aws s3` (`mb`, `cp` of 100 MiB, `sync`, `ls`, `rm`, `rb`, `s3api head-object`) against it; asserts exit codes, `rclone check`'s "0 differences found", the no-op second sync, the seeded `x-amz-meta-mtime` in `lsl`, byte-for-byte downloads and the composite multipart ETag. Also the AWS .NET SDK `TransferUtility` round trip of a 200 MiB file with concurrency 4 against a 64 MiB part buffer (exercises out-of-order parts), with peak working set asserted < 300 MiB. Each tool runs from an installed binary when one is on `PATH`, otherwise in a container reaching the host as `host.docker.internal`; when neither is available every test skips with the reason, unless `PSPS_REQUIRE_DOCKER=1` (CI) makes it a failure. `rclone mount` (needs FUSE) and `s3cmd`, both named in FS §14.4, are **not** automated — they are checked by hand before a release. | Testcontainers, `rclone/rclone` image, `amazon/aws-cli` image |
| Fault injection | `FaultyAdapter` decorator (used in unit + integration) that injects `StorageQuotaExceeded`, `StorageUnavailable`, latency, and truncated reads at configurable points to test fallback, breaker, and size-mismatch handling. | — |
| Performance smoke | 1 GiB upload/download through the proxy to LocalFs with `Stopwatch`; assert peak working set < 300 MiB (`Process.PeakWorkingSet64`). | xunit (`[Trait("perf")]`) |

CI (`ci.yml`): build (warnings as errors) → unit + index + contract(LocalFs, MinIO) + integration → conformance (needs Docker) → publish image on tag. Live tests are a separate manual workflow.

---

## 15. Open points deferred (with defaults chosen)

| Topic | Default in v1 | Revisit when |
|---|---|---|
| Folder shares | files only | first request |
| Web UI | none (S3 tools / CLI) | after v1 |
| Multi-user | none | never in this codebase's v1 design; auth layer is scope-based so users could be added later |
| Per-partition encryption | none (ADR-0002) | if a "sensitive" volume is wanted, add as an adapter decorator later |
| Box adapter | post-v1 | M11 |
