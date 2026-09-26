# M11 — Deployment, hardening, release

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf` before every commit (run test assemblies as `dotnet <assembly>.dll` when `dotnet test` reports "zero tests ran" under concurrency; see the memory note on blocked apphost exes). Steps use checkbox syntax. Conformance (`tests/Psps.S3Conformance`, needs Docker) is re-run for Task 10, which touches the S3 surface. Live suites are run by hand only when credentials exist.

**Goal:** ps-ps is shippable: a `docker compose` stack (psps + Caddy with automatic TLS, plus a zero-setup `dev` profile with MinIO and two seeded LocalFs partitions), a VPS runbook that reaches a working HTTPS proxy in under 15 minutes, Prometheus metrics at `/metrics`, the hardening items of DS §9.4 and FS §19 proven by tests and CI scans, a tag-triggered release that publishes a multi-arch image and CLI binaries for Windows, macOS and Linux, and final docs (a committed OpenAPI document, a README quick start, an FS §20 coverage table, a release checklist). The M10 carry list is closed first, because two of its items (OneDrive refresh-token rotation, the Core case guard) are correctness defects a release must not ship with.

**Architecture:** No new projects. Deployment lives in `deploy/` (`docker-compose.yml`, `Caddyfile`, `README.md`, the existing `Dockerfile` made cross-arch). Seeding is one more step in `StartupInitializer`, beside the bootstrap admin key. Metrics use `prometheus-net.AspNetCore` (already pinned in `Directory.Packages.props`, named by DS §13) from `Psps.Server` only; Core stays metrics-free and exposes counters through a tiny `ITransferMeter`-style abstraction the server implements. Release automation is a second workflow, `.github/workflows/release.yml`, triggered by `v*` tags; CI gains a vulnerability, Semgrep and dependency-review job and a Compose smoke job.

**Tech Stack:** .NET 10 / ASP.NET Core minimal APIs; `prometheus-net.AspNetCore 8.2.1`; Docker Buildx (`linux/amd64`, `linux/arm64`); Caddy 2; MinIO + `minio/mc` (dev profile only); GitHub Actions (`docker/setup-buildx-action`, `docker/build-push-action`, `actions/dependency-review-action`, Semgrep's `semgrep/semgrep` container); xunit.v3, FluentAssertions 7.

**Spec:** FS §4.2, §7, §12.4, §13, §15, §18, §19, §20; DS §5, §5.3, §7.1, §7.3–7.5, §9.1, §9.4, §10.1, §11, §12, §13, §14, §15; ADR-0004, ADR-0015, ADR-0020, ADR-0021; `docs/IMPLEMENTATION_PLAN.md` M11 and the M10 record's "Carries into M11".

## Global Constraints

- Same as M1–M10: `Psps.Core` references no ASP.NET, no EF Core, no provider SDK and no metrics library; never buffer a whole file; files stored as-is under `<root>/` (ADR-0002, ADR-0009); only the FS §7 list deletes a provider object (nothing in this milestone adds a path to it); secrets encrypted at rest, never logged, never returned; warnings as errors; nullable; all I/O async with `CancellationToken` last; no `TODO` without an issue reference.
- Multipart parts are forwarded and hashed strictly in order (DS §6.2); Task 10's `UploadPartCopy` feeds its source range through the SAME part pipeline as `UploadPart` — never a second hashing path.
- Metric names are exactly DS §13's: `psps_requests_total{api,route,status}`, `psps_transfer_bytes_total{direction,partition}`, `psps_provider_requests_total{provider,partition,outcome}`, `psps_partition_free_bytes{partition}`, `psps_jobs{kind,status}`, `psps_upload_sessions_active`, `psps_part_buffer_bytes`. No label ever carries a user path, a key, a token or a query string.
- The Docker image stays `mcr.microsoft.com/dotnet/aspnet:10.0`, non-root, `/data` volume, `EXPOSE 8080`, healthcheck `curl -f localhost:8080/healthz` (DS §12). Platforms: `linux/amd64`, `linux/arm64` (FS §19).
- CLI binaries: `win-x64`, `osx-arm64`, `linux-x64` (IP M11 step 3), self-contained single-file (ruling below).
- Every spec deviation updates the spec and adds `docs/adr/00NN-<slug>.md` in the same commit. Next free ADR number: **0024**.
- Commit messages `M11.<task>: <what>` with the session trailers; implementers stage only their own paths by name and `git status` before committing. `psps.excalidraw` at the repo root is the user's untracked file — never stage, move or delete it.

## Review Focus

1. **Seeding on a second start.** `PSPS_SEED_PARTITIONS` still set after the partitions exist (every Compose restart) must create nothing, change nothing and not fail startup; a seed whose config carries an S3 secret must store it encrypted and never log the JSON. → Task 5, `SeedPartitionsTests.A_restart_with_the_same_seed_changes_nothing` and `A_seeded_secret_is_encrypted_and_never_logged`.
2. **Refresh-token write-back under failure and concurrency.** A failed write-back (index locked, partition removed meanwhile) must not fail the provider call that obtained the token; two rotations in quick succession must leave the NEWEST token stored; the write-back must not rebuild the adapter that is using the token. → Task 1, `RefreshTokenWriteBackTests`.
3. **Metric label cardinality and leakage.** A request to `/photos/2025/private-name.jpg` over S3 or `/v1/files/content?path=…` must produce a `route` label that is the route template or the S3 operation name, never the path, key or query. → Task 6, `MetricsEndpointTests.No_label_carries_a_user_path_or_key`.
4. **Case-only rename of the same node.** `/x/a.txt` → `/x/A.txt` (a rename of the object itself, not a collision with a sibling) must still succeed on a case-insensitive partition; only a DIFFERENT live sibling differing by case is a `409`. → Task 2, `CaseGuardTests.A_case_only_rename_of_the_node_itself_is_allowed`.
5. **Release version.** A binary or image built from tag `v1.2.3` must report `1.2.3` from `psps --version` and from `GET /v1/status`, not the `0.1.0` in `Directory.Build.props`. → Task 8, the release workflow's own smoke step plus `VersionTests.The_informational_version_is_overridable_at_build_time`.

---

## Carried into M11 (from the M10 close-out — `docs/IMPLEMENTATION_PLAN.md` M10 "Carries into M11")

Tasks 1–4 close these. Listed here so the final review can tick them off:

1. Persist rotated refresh tokens (Task 1).
2. `DeleteFolderIfEmptyAsync` list-then-delete race → folder-scoped lease in `LeasedAdapter` + ADR (Task 3).
3. Upload response timer and bounded error bodies in `OneDriveClient`/`DropboxClient` (Task 4).
4. Core case guard for move, copy, folder move; `EnsureFolderAsync` case merge; upload guard compares the leaf only; `StorageConflictException` → `409` in FS §15 (Task 2).
5. Drive `CopyAsync` self-name refusal; one Core `Nfc` helper instead of three private ones (Task 2).
6. Clocks and `Retry-After`: attempt CTS and `RetryAfterOf` on the pipeline's `TimeProvider`; `AwaitCopyAsync` honours `Retry-After` (Task 4).
7. OneDrive `POST …/copy` retry non-idempotence — documented in DS §7.4 (Task 4).
8. OneDrive `PutAsync` mtime-`PATCH` failure — stays a live question, restated in the M11 record (Task 11).
9. LocalFs `StatAsync` O(entries) sentence in DS §7.1; the case-spelling contract fact's CI skip noted in DS §5 (Task 4).
10. Test and CLI quality: third `BuildAdd*` body; `StartFlowOrDiscard` fact; Dropbox missing-client hint says `clientId`/`appKey` consistently; live `DropboxCaseGuardTests.DisposeAsync` tolerates 404; the 320 MiB live fact streams instead of holding ~640 MiB (Task 1).
11. `GoogleDriveUploadSession` session URI absolute-HTTPS check (Task 1); `OAuthClientFields` Dropbox-named fields in Core (Task 1).
12. Watch items: loop-run `OneDriveListingTests.An_empty_folder_yields_nothing` 50× before acting; `Scenario5TrashTests` teardown lock — fix in `PspsFactory` only if it recurs (Task 11 records the outcome).

## Existing code the tasks build on (read these, do not re-derive)

- Hosting: `src/Psps.Server/PspsServer.cs` (`BuildApp` line ~45, `ConfigureKestrel` ~52, log enrichers ~69, service registration, `ConfigurePipeline` ~445 — middleware order: RequestId → SerilogRequestLogging → PayloadTooLarge → InsecureTransport → ExceptionHandler → ForwardedHeaders (only if proxies configured) → EmptyJsonBody → Routing → RateLimiter → Authentication → Authorization → Map* (S3 last) → `MapOpenApi` ~527), `src/Psps.Server/Hosting/StartupInitializer.cs` (`StartAsync` order; `BootstrapAdminKeyAsync` lines 104–136 is the template for seeding), `InsecureTransportMiddleware.cs`, `LogRedaction.cs` (`LogRedactionEnricher` — top-level property NAMES only; `RequestPathRedactionEnricher`), `ShareResponseHeadersFilter.cs`, `PspsExceptionHandler.cs` (`Map`, lines 65–110), `src/Psps.Server/Api/S3/S3Headers.cs`, `S3ErrorMapper.cs`, `src/Psps.Server/Api/Rest/StatusEndpoints.cs` (free bytes per partition, version), `ContentStreaming.cs`.
- Core: `src/Psps.Core/Services/PartitionService.cs` (`AddAsync(PartitionCreate, ct)` line 47; private `EncryptConfig` ~637), `PartitionService.OAuth.cs` (`CompleteReauthAsync` 84–115 — the config write-back model), `src/Psps.Core/Auth/RefreshTokenSource.cs` (rotation at 151–156, memory only), `src/Psps.Core/Adapters/LeasedAdapter.cs`, `AdapterRegistry.cs` (cache key `{Id}:{UpdatedAt.UtcTicks}` line ~143 — bumping `UpdatedAt` rebuilds the adapter), `NamespaceService.cs` / `NamespaceService.Folders.cs` (move, copy, folder move; `DeleteFolderIfEmptyBestEffortAsync` ~630), `BlobService.cs` (`DeleteEmptySlotBestEffortAsync` ~397), `UploadPreparer.cs` (the M10 case guard, leaf-only), `PartBufferService.cs` (`InflightBytes`), `src/Psps.Core/Jobs/JobStatus.cs`, `src/Psps.Core/Paths/PathRules.cs` (`metrics` already reserved).
- Adapters: `OneDriveClient.cs` (`SendOnceAsync`, `SendRawAsync`, `Attempt`), `OneDriveErrors.cs` (`FromResponseAsync`, `RetryAfterOf`), `OneDriveAdapter.cs` (`AwaitCopyAsync` ~705, `Nfc` ~897), `DropboxClient.cs`, `DropboxErrors.cs` (`RetryAfterOf` ~476), `DropboxPaths.Nfc`, `GoogleDriveAdapter.cs` (`CopyAsync`, `Nfc` ~656), `GoogleDriveUploadSession.cs` (`BeginAsync` 144–146, `ParseState` 483–502), `GraphJson.IsUploadUrl` (the absolute-HTTPS check to copy), the four `*Pipeline.cs` (`ExecuteAsync<T>(action, retry, operation, ct)`, `IsProviderFailure`).
- CLI: `src/Psps.Cli/Program.cs` (`RootCommand`, default `VersionOption`), `src/Psps.Cli/Commands/PartitionCommands.cs` (`BuildAddGdrive`/`BuildAddOnedrive`/`BuildAddDropbox`, `StartFlowOrDiscard`).
- Tests: `tests/Psps.Server.Tests/PspsFactory.cs` (`EnvGate` around `PSPS_BOOTSTRAP_ADMIN_KEY`/`PSPS_RESTORE_FROM` — seeding's env var gets the same treatment), `PspsFactoryOptions.cs`, `Support/CapturingLogSink.cs` (`Logs.Mark()`/`TextSince()`), `Logging/RequestPathRedactionEnricherTests.cs`, `TransportAndRestartTests.cs`, `Acceptance/*`, `tests/Psps.Adapters.Contract/Http/ScriptedHandler.cs`.
- Deploy/CI: `deploy/Dockerfile` (framework-dependent publish, single-arch), `.github/workflows/ci.yml` (build-test job; docker job builds and runs `--version`).

## Shared contracts (defined once here; tasks reference them)

```csharp
// Psps.Core.Auth — Task 1. Rotation write-back.
public sealed class RefreshTokenSource
{
    // ctor gains a trailing optional parameter:
    //   Func<string, CancellationToken, Task>? onRotated = null
    // Invoked (awaited, exceptions caught and logged by the caller-supplied delegate's owner, never rethrown)
    // after a refresh response carries a refresh_token different from the one held. Called under the same
    // single-flight semaphore as the refresh, so two rotations are delivered in order.
}

// Psps.Core.Abstractions.Storage — Task 1. How an adapter factory learns where to write a rotated token.
public sealed record PartitionConfig(/* existing fields */, Func<string, string, CancellationToken, Task>? PersistSecret = null);
//   PersistSecret(fieldName, plaintextValue, ct): encrypts through ISecretProtector and updates ONLY that field of
//   partitions.config_json with a targeted UPDATE that does NOT touch updated_at (so AdapterRegistry keeps the
//   live adapter, which already holds the new token). Supplied by AdapterRegistry, implemented in PartitionService.

// Psps.Core.Abstractions.Index — Task 1
public interface IPartitionRepository { /* existing */ Task UpdateConfigFieldAsync(string partitionId, string field, string encryptedValue, CancellationToken ct); }

// Psps.Core.Paths — Task 2. The one NFC helper (ADR-0015).
public static class Nfc { public static string Of(string name); }   // IsNormalized(FormC) ? name : Normalize(FormC); ArgumentException → name

// Psps.Core.Adapters.LeasedAdapter — Task 3. Folder-scoped lease (ADR-0024).
//   internal FolderLeases: per-adapter map ProviderPath(folder) → AsyncReaderWriterLock-style counter.
//   Shared lease on every ancestor folder of the target for EnsureFolderAsync, PutAsync, BeginUploadAsync,
//   ResumeUploadAsync (held until the session completes/aborts/disposes), MoveAsync, CopyAsync (destination ancestors);
//   exclusive lease on the folder itself for DeleteFolderIfEmptyAsync. Exclusive waits are bounded (5 s default)
//   and a timeout is a no-op "not empty" answer — DeleteFolderIfEmpty is already best-effort at every caller.

// Psps.Core.Services — Task 5. Seeding.
public sealed record SeedPartition(string Name, string Provider, string? Root, JsonObject Config, IReadOnlyList<string>? Tags, int? Priority);
//   Parsed from PSPS_SEED_PARTITIONS (a JSON array of objects with exactly those camelCase properties).
//   StartupInitializer.SeedPartitionsAsync: for each entry whose Name is not already a partition → PartitionService.AddAsync.

// Psps.Core.Abstractions — Task 6. Metrics without a metrics library in Core.
public interface IPspsMetrics
{
    void TransferBytes(string direction /* "in" | "out" */, string partition, long bytes);
    void ProviderRequest(string provider, string partition, string outcome /* "ok" | "error" | "throttled" | "unavailable" */);
}
//   Core default: NullPspsMetrics. Server: PrometheusPspsMetrics (prometheus-net). Gauges (free bytes, jobs,
//   sessions, part buffer) are collected on scrape by a server-side collector reading existing repositories/services.
```

---

## Task 1: OAuth-adapter carries — refresh-token write-back, Drive session URI, CLI and live-test quality

**Files:**
- Modify: `src/Psps.Core/Auth/RefreshTokenSource.cs` (`onRotated`), `src/Psps.Core/Abstractions/Storage/PartitionConfig.cs` (`PersistSecret`), `src/Psps.Core/Abstractions/Index/IPartitionRepository.cs` + `src/Psps.Index/Repositories/PartitionRepository.cs` (`UpdateConfigFieldAsync` — `ExecuteUpdateAsync` over `config_json` via `json_set`, or read-modify-write inside a transaction; `updated_at` untouched), `src/Psps.Core/Adapters/AdapterRegistry.cs` (supply `PersistSecret`), `src/Psps.Core/Services/PartitionService.cs` (a `PersistSecretAsync(partitionId, field, value, ct)` that encrypts only `x-secret` fields and refuses any other field name), `src/Psps.Adapters.OneDrive/OneDriveClient.cs` + `src/Psps.Adapters.Dropbox/DropboxClient.cs` (pass `onRotated` → `PersistSecret("refreshToken", …)`), `src/Psps.Adapters.GoogleDrive/GoogleDriveUploadSession.cs` (absolute-HTTPS check at `BeginAsync` and `ParseState`, mirroring `GraphJson.IsUploadUrl`; a violation is `StorageSessionLostException` on resume and `StorageUnavailableException` on begin), `src/Psps.Core/Abstractions/Storage/OAuthClientFields.cs` (provider-neutral names with a per-provider alias map; update `tests/Psps.Server.Tests/Fakes/FakeOAuthAdapterFactory.BuildSchema` to derive from it instead of hand-mirroring), `src/Psps.Cli/Commands/PartitionCommands.cs` (fold the three `BuildAdd*` bodies into one `BuildAddOAuth(kind, …)`; the Dropbox missing-client hint names `providers.dropbox.appKey` AND the REST `clientId` field it is sent as), `tests/Psps.Adapters.Live/Dropbox/DropboxCaseGuardTests.cs` (`DisposeAsync` tolerates `StorageNotFoundException`), the 320 MiB live fact (stream a generated sequence through a hashing stream instead of materialising two arrays), `docs/providers/onedrive.md` (remove the 90-day restart warning; say rotated tokens are persisted), `docs/DESIGN_SPEC.md` §9.1 (rotation write-back sentence)
- Create: `docs/adr/0026-rotated-refresh-tokens-are-written-back.md`
- Test: `tests/Psps.Core.Tests/Auth/RefreshTokenSourceTests.cs` (+ rotation callback facts), `tests/Psps.Server.Tests/Partitions/RefreshTokenWriteBackTests.cs` (new), `tests/Psps.Adapters.Contract/GoogleDrive/GoogleDriveUploadSessionTests.cs` (+ URI facts), `tests/Psps.Server.Tests/Cli/PartitionAddOAuthTests.cs` (+ `StartFlowOrDiscard` fact)

**Interfaces:** Produces `RefreshTokenSource(..., onRotated)`, `PartitionConfig.PersistSecret`, `IPartitionRepository.UpdateConfigFieldAsync`. Consumes the M10 OAuth plumbing.

- [ ] **Step 1: failing `RefreshTokenSource` facts.** Over the scripted handler: a response carrying a NEW `refresh_token` invokes `onRotated` once with it; a response repeating the held token or omitting it does not invoke it; an `onRotated` that throws does not fail `GetAccessTokenAsync` (the token is still returned and cached); two sequential rotations deliver A then B in order.
- [ ] **Step 2: implement** the callback inside the existing single-flight section, catching and swallowing (the delegate's owner logs).
- [ ] **Step 3: failing write-back facts** (`RefreshTokenWriteBackTests`, server level, with a fake OAuth adapter factory whose adapter owns a `RefreshTokenSource` over a scripted token endpoint that rotates): after one provider call, `partitions.config_json.refreshToken` decrypts to the rotated value; `updated_at` is unchanged and `AdapterRegistry` returns the SAME adapter instance afterwards; the stored value is `enc:v1:` ciphertext and the plaintext appears in no log line (`Logs.TextSince`); a restart (`RestartAsync`) uses the rotated token (the scripted endpoint refuses the original with `invalid_grant`); a write-back racing a `DELETE /v1/partitions/{id}` completes the provider call and logs one Warning; `PersistSecretAsync` with a non-secret field name throws `ArgumentException`.
- [ ] **Step 4: implement** `UpdateConfigFieldAsync`, `PartitionService.PersistSecretAsync`, the registry hook and the two client wirings. Log a failed write-back at Warning with the partition id, never the value.
- [ ] **Step 5: Drive session URI.** Failing facts: a `Location` that is relative is resolved against the endpoint and then must be absolute HTTPS; `http://…` or a relative value in a persisted `{"v":1,…}` state makes `Resume` throw `StorageSessionLostException`; a valid HTTPS URI round-trips. Implement.
- [ ] **Step 6: CLI and live-test quality.** Fold `BuildAdd*`; add the `StartFlowOrDiscard` fact (a flow started and then abandoned by a failing listener is discarded server-side: `oauth/start`'s state no longer completes); fix the Dropbox hint; `OAuthClientFields` neutral names with the fake schema derived from it; the two live-test fixes (compile-verified; they skip without credentials).
- [ ] **Step 7: docs + ADR-0026** (write-back does not bump `updated_at`, why; cost if wrong). Gate; commit `M11.1: persist rotated refresh tokens, Drive session-URI check, OAuth CLI and live-test carries`.

---

## Task 2: Core case guard, `StorageConflictException` → 409, one `Nfc` helper, Drive self-copy refusal

**Files:**
- Create: `src/Psps.Core/Paths/Nfc.cs`, `docs/adr/0025-case-only-collisions-answer-409.md`, `tests/Psps.Core.Tests/Services/CaseGuardTests.cs`, `tests/Psps.Server.Tests/Api/CaseCollisionTests.cs`
- Modify: `src/Psps.Core/Services/NamespaceService.cs` + `NamespaceService.Folders.cs` (guard in move, copy, folder move — before any provider call), `src/Psps.Core/Services/UploadPreparer.cs` (compare EVERY path segment below the root against the provider's spelling, not only the leaf), the three OAuth adapters' `EnsureFolderAsync` (a `nameAlreadyExists` / `path/conflict/folder` / Drive name match is success ONLY when the existing folder's provider spelling equals the requested segment ordinally after NFC; otherwise `StorageConflictException`), `src/Psps.Adapters.GoogleDrive/GoogleDriveAdapter.cs` (`CopyAsync` refuses when source and destination resolve to the same name in the same parent — `StorageConflictException`, no delete), the three private `Nfc` helpers → `Psps.Core.Paths.Nfc.Of`, `src/Psps.Server/Hosting/PspsExceptionHandler.cs` (`StorageConflictException` → `409 Conflict`, logged at Warning), `src/Psps.Server/Api/S3/S3ErrorMapper.cs` (→ `409 OperationAborted`), `docs/FUNCTIONAL_SPEC.md` §15 (the mapping, and one sentence: "a move, copy, folder move, upload or folder creation whose target differs only by letter case from a different live sibling on a partition whose provider matches names case-insensitively answers `409 Conflict` and changes nothing"), `docs/DESIGN_SPEC.md` §5.4 (the mapping row)

**Interfaces:** Produces `Psps.Core.Paths.Nfc.Of(string)`; the Core case guard (a private `EnsureNoCaseSiblingAsync(partition, providerPath, excludingNodeId, ct)` on `NamespaceService`, reusing the index — the guard reads the INDEX's children of the destination parent on that partition, case-insensitively after NFC, and only falls back to an adapter `StatAsync` when the adapter lacks `CaseSensitive`); the 409 mapping. Consumes M10's `UploadPreparer` guard.

- [ ] **Step 1: failing Core facts** (`CaseGuardTests`, fake adapter without `CaseSensitive`): moving `/x/notes.txt` → `/x/report.txt` beside a live `/x/Report.txt` on the same partition throws `ConflictException` and the fake records ZERO provider calls; the same for copy and for a folder move `/a` → `/B` beside `/b`; **`A_case_only_rename_of_the_node_itself_is_allowed`** (`/x/a.txt` → `/x/A.txt`, no sibling) succeeds; a sibling on a DIFFERENT partition is not a conflict (different provider namespace); with `CaseSensitive` set, all of the above pass through; an upload to `/Docs/new.txt` beside a live folder `/docs` on the same partition throws before any folder is created (segment compare, not just leaf).
- [ ] **Step 2: implement** the guard and the segment-wise upload compare.
- [ ] **Step 3: failing adapter facts** (scripted handlers): each OAuth adapter's `EnsureFolderAsync("/Docs")` when the provider already holds `/docs` throws `StorageConflictException` and creates nothing; when it holds exactly `/Docs` it succeeds; Drive `CopyAsync` with destination == source name in the same parent throws `StorageConflictException` and issues no `files.delete`.
- [ ] **Step 4: implement**; replace the three `Nfc` helpers.
- [ ] **Step 5: failing HTTP facts** (`CaseCollisionTests`): a REST move onto a case-sibling answers `409` with code `Conflict`; an adapter `StorageConflictException` surfacing from a stub answers `409 Conflict` (REST) and `409 OperationAborted` (S3), not `502`; existing conflict paths (`AlreadyExists`, `If-None-Match: *`) are unchanged. Implement the two mapper arms.
- [ ] **Step 6: docs + ADR-0025.** Gate; commit `M11.2: a Core case guard for move, copy and folder creation; StorageConflictException answers 409; one Nfc helper`.

---

## Task 3: folder-scoped lease closes the `DeleteFolderIfEmptyAsync` race

**Files:**
- Create: `src/Psps.Core/Adapters/FolderLeases.cs`, `docs/adr/0024-folder-scoped-lease-for-empty-folder-deletes.md`, `tests/Psps.Core.Tests/Adapters/FolderLeasesTests.cs`, `tests/Psps.Core.Tests/Adapters/LeasedAdapterFolderLeaseTests.cs`
- Modify: `src/Psps.Core/Adapters/LeasedAdapter.cs` (take shared/exclusive folder leases per the shared contract; the session wrapper releases its shared lease with its instance lease), `docs/DESIGN_SPEC.md` §5.2 (folder handling: the lease), `docs/FUNCTIONAL_SPEC.md` §7 (no wording change expected; confirm the `DeleteFolderIfEmptyAsync` clause still reads true)

**Interfaces:** Produces the folder lease inside `LeasedAdapter` (no public API change). Consumes nothing new.

- [ ] **Step 1: failing `FolderLeases` facts:** shared leases on the same folder coexist; an exclusive waits for shared holders on that folder and blocks new shared ones on it; a shared lease on `/a/b/c` holds `/a`, `/a/b`, `/a/b/c` (ancestors) so an exclusive on `/a/b` waits; an exclusive on `/a/x` does not wait for `/a/b/c`; an exclusive wait past its timeout returns `false` without acquiring; disposal releases in every order; no entry leaks after all holders release (the map is empty).
- [ ] **Step 2: implement** `FolderLeases` (a `Dictionary<string, State>` under one lock plus `TaskCompletionSource` waiters — no new package; keys are provider paths compared ordinally).
- [ ] **Step 3: failing `LeasedAdapter` race fact:** a fake adapter whose `DeleteFolderIfEmptyAsync` lists (empty), then yields on a gate, then deletes recursively; start `DeleteFolderIfEmptyAsync("/a")`, and while it is inside its critical section start `PutAsync("/a/f.txt")` — the put must not begin until the delete finished, and after both, `/a/f.txt` exists. Reverse order: a put in flight makes the delete wait; a session begun under `/a` holds the lease until `CompleteAsync`. A delete that times out waiting answers without calling the inner adapter.
- [ ] **Step 4: implement** in `LeasedAdapter`. Gate; ADR-0024 (why the lease is per adapter instance and in-process only — single-process deployment, ADR-0004; cost if wrong). Commit `M11.3: a folder-scoped lease closes the empty-folder delete race`.

---

## Task 4: OneDrive and Dropbox HTTP hardening, clocks, `Retry-After`; small spec notes

**Files:**
- Modify: `src/Psps.Adapters.OneDrive/OneDriveClient.cs`, `OneDriveErrors.cs`, `OneDriveAdapter.cs` (`AwaitCopyAsync`), `OneDriveUploadSession.cs`; `src/Psps.Adapters.Dropbox/DropboxClient.cs`, `DropboxErrors.cs`, `DropboxUploadSession.cs`; both `*ResilienceOptions.cs` (`ResponseWaitTimeout`, default 5 min; `MaxErrorBodyBytes`, default 64 KiB); `docs/DESIGN_SPEC.md` §7.1 (LocalFs `StatAsync` is O(entries) on case-insensitive hosts), §5 (the case-spelling contract fact skips on case-sensitive CI adapters), §7.4 (a retried `POST …/copy` is not idempotent; a duplicate answers `nameAlreadyExists` and nothing is lost), §7.4/§7.5 (response-wait timer, bounded error bodies)
- Test: `tests/Psps.Adapters.Contract/OneDrive/OneDriveResilienceTests.cs`, `tests/Psps.Adapters.Contract/Dropbox/DropboxResilienceTests.cs` (+ facts), `OneDriveOperationsTests.cs` (copy polling)

**Interfaces:** Both clients take the pipeline's `TimeProvider`. Produces `ResponseWaitTimeout` and `MaxErrorBodyBytes` options.

- [ ] **Step 1: failing timer facts** with `FakeTimeProvider`-style control (the repo's existing fake clock or `Microsoft.Extensions.TimeProvider.Testing` if already referenced — do not add a package if the repo has one): a body-carrying upload whose request body has been fully sent but whose response never arrives fails with `StorageUnavailableException` after `ResponseWaitTimeout` of FAKE time, for simple put, fragment/append and session completion, on both providers; the timer does not start while the body is still streaming (a slow 1-byte-per-tick body longer than the timeout succeeds).
- [ ] **Step 2: implement** — wrap the request content in a content that signals "fully written" (`SerializeToStreamAsync` completion), then arm a CTS on the `TimeProvider`, linked into the send.
- [ ] **Step 3: failing bounded-body facts:** an error response with a 10 MiB body is mapped reading at most `MaxErrorBodyBytes` (assert on the bytes the scripted stream handed out) and still maps its code when the JSON fits; a truncated JSON maps by status alone.
- [ ] **Step 4: implement** a shared `ReadBoundedStringAsync(HttpContent, int max, ct)` in each adapter's errors class.
- [ ] **Step 5: failing clock facts:** `RetryAfterOf` with an HTTP-date computes against the injected `TimeProvider`; the attempt-timeout CTS fires on fake time; `AwaitCopyAsync` waits the monitor's `Retry-After` (e.g. 7 s) instead of `CopyPollInterval` when present.
- [ ] **Step 6: implement; DS notes. Loop-run** `OneDriveListingTests.An_empty_folder_yields_nothing` 50× (`--filter-method` in a loop) and record the result in the task report. Gate; commit `M11.4: response-wait timer, bounded error bodies, injected clocks and Retry-After for OneDrive and Dropbox`.

---

## Task 5: Compose stack, Caddy, dev seeding, VPS runbook

**Files:**
- Create: `deploy/docker-compose.yml`, `deploy/Caddyfile`, `deploy/README.md`, `deploy/.env.example`, `src/Psps.Core/Services/SeedPartitions.cs` (parse + validate `SeedPartition[]`), `tests/Psps.Server.Tests/Hosting/SeedPartitionsTests.cs`, `tests/Psps.Core.Tests/Services/SeedPartitionsParseTests.cs`
- Modify: `src/Psps.Server/Hosting/StartupInitializer.cs` (`SeedPartitionsAsync` right after `BootstrapAdminKeyAsync`), `tests/Psps.Server.Tests/PspsFactory.cs` + `PspsFactoryOptions.cs` (`SeedPartitionsJson`, set/restored under `EnvGate`), `.github/workflows/ci.yml` (a `compose-smoke` job), `docs/FUNCTIONAL_SPEC.md` §18 (the JSON shape), `docs/DESIGN_SPEC.md` §12 (as built), `docs/providers/README.md` (point the "Adding OneDrive/Dropbox in the dev profile" section at the real file), `README.md` (the Compose command now works)

**Interfaces:** Produces `SeedPartition`, `SeedPartitions.Parse(string json) : IReadOnlyList<SeedPartition>` (throws `ValidationException` naming the index and property, never echoing values), `StartupInitializer.SeedPartitionsAsync`. Consumes `PartitionService.AddAsync`.

- [ ] **Step 1: failing parse facts:** a valid array parses; unknown properties are refused; a missing `name`/`provider`/`config` is refused naming `[1].provider` etc.; duplicate names in one seed are refused; the exception message never contains a config value (seed a secret canary and assert).
- [ ] **Step 2: failing startup facts** (`SeedPartitionsTests`, two LocalFs seeds in temp dirs): first start creates both with the given tags/priority; **`A_restart_with_the_same_seed_changes_nothing`** (same ids, same `updated_at`, no rescan job enqueued twice); a seed whose name already exists with a DIFFERENT config is left alone and logs one Information line; **`A_seeded_secret_is_encrypted_and_never_logged`** (an S3-shaped seed against a stub S3 factory: stored `secretAccessKey` is `enc:v1:`, the canary appears in no log line — including when the add FAILS); a seed that fails `AddAsync` fails startup with an exception naming the seed's `name` (fail-fast ruling), and `/readyz` never turns ready.
- [ ] **Step 3: implement.**
- [ ] **Step 4: Compose + Caddy.** `docker-compose.yml`: service `psps` (build `..` with `deploy/Dockerfile`, image `ghcr.io/${PSPS_IMAGE_OWNER:-lockerbill}/psps:${PSPS_VERSION:-latest}`, volume `psps-data:/data`, env `PSPS_SERVER__PUBLICURL=https://${PSPS_PUBLIC_HOST}`, `PSPS_SERVER__TRUSTEDPROXIES__0=` the Caddy container's address via a fixed-subnet network `psps-net` (e.g. `172.30.0.0/24`, Caddy at `172.30.0.2`), `PSPS_BOOTSTRAP_ADMIN_KEY`, no published port); service `caddy` (`caddy:2`, ports 80/443/443-udp, `Caddyfile` mounted, volumes `caddy-data`, `caddy-config`); `dev` profile adds `minio` (healthchecked), `minio-init` (`minio/mc`, creates bucket `psps-dev`, exits), `psps` gets `PSPS_SEED_PARTITIONS` with two LocalFs partitions (`/data/local-a`, `/data/local-b`, 5 GiB each) and one S3 partition on MinIO, `depends_on: minio-init: condition: service_completed_successfully`, and in `dev` the host defaults to `localhost` (Caddy's internal CA). `Caddyfile`: `{$PSPS_PUBLIC_HOST} { reverse_proxy psps:8080 { flush_interval -1 } request_body { max_size 0 } header Strict-Transport-Security "max-age=31536000" }` plus a commented wildcard block for virtual-hosted S3 with a DNS-challenge note, and `/metrics` answered `404` at the proxy unless `PSPS_EXPOSE_METRICS` is set (a `@metrics path /metrics` matcher).
- [ ] **Step 5: `deploy/README.md`** — the VPS walkthrough, timed to fit 15 minutes: prerequisites (a VPS with Docker + Compose plugin, a domain), DNS A/AAAA record, `git clone` or download the release's `deploy/` bundle, `cp .env.example .env` and set `PSPS_PUBLIC_HOST` + `PSPS_BOOTSTRAP_ADMIN_KEY` (with the command that generates a valid key shape — `docker run --rm ghcr.io/…/psps auth key generate` if it exists, else document the `psps_<8>_<43 base64url>` shape and an `openssl` one-liner that produces it; check `ApiKeyFormat` for the exact shape), `docker compose up -d`, verify (`curl https://host/healthz`, `psps --server https://host --key … status`), add a first partition, an S3 credential and an rclone remote; volumes and what lives in each; **backing up `master.key`** (what losing it costs — DS §9.1 — and a `docker compose cp` command to copy it off the host; index snapshots are not a substitute); upgrades (`docker compose pull && up -d`); the optional wildcard DNS for virtual-hosted S3; the `dev` profile. Include a "timing" table for the executor to fill if a VPS is available.
- [ ] **Step 6: CI `compose-smoke` job** (needs `docker`): `docker compose -f deploy/docker-compose.yml --profile dev up -d --build --wait`, then `curl -skf https://localhost/healthz` through Caddy, `curl -skf -H "Authorization: Bearer $KEY" https://localhost/v1/partitions` lists the three seeded partitions, and an `aws s3` or `curl` PUT/GET round trip is optional; always `docker compose logs` and `down -v`. The bootstrap key for the job is a fixed test-shaped value in the workflow env (not a secret — the stack is ephemeral).
- [ ] **Step 7: validate** `docker compose config` locally if Docker is present (record in the report if not). Gate; commit `M11.5: Compose stack with Caddy, dev seeding, VPS runbook, Compose smoke in CI`.

---

## Task 6: Prometheus metrics at `/metrics`

**Files:**
- Create: `src/Psps.Core/Abstractions/IPspsMetrics.cs` (+ `NullPspsMetrics`), `src/Psps.Server/Metrics/PrometheusPspsMetrics.cs`, `src/Psps.Server/Metrics/RequestMetricsMiddleware.cs`, `src/Psps.Server/Metrics/StateGaugesCollector.cs`, `src/Psps.Server/Metrics/MetricsEndpoints.cs`, `docs/adr/0027-metrics-endpoint-authentication.md`, `tests/Psps.Server.Tests/Metrics/MetricsEndpointTests.cs`, `tests/Psps.Core.Tests/Services/TransferMeteringTests.cs`
- Modify: `src/Psps.Server/Psps.Server.csproj` (+ `prometheus-net.AspNetCore`), `PspsServer.cs` (registration; middleware placed after `UseRouting` so the endpoint's route template and markers are known), `src/Psps.Core/Services/UploadService.cs` + `UploadSessionService.Parts.cs` (count `in` bytes per partition on commit/part success), `src/Psps.Server/Api/Rest/ContentStreaming.cs` + `src/Psps.Server/Api/S3/ObjectHandlers.cs` (count `out` bytes actually written, including on abort), `src/Psps.Core/Adapters/LeasedAdapter.cs` or `AdapterRegistry.cs` (a metering wrapper that records `psps_provider_requests_total` per adapter call with the partition NAME and provider kind; outcome from the exception type: none → `ok`, `StorageRateLimitedException` → `throttled`, `StorageUnavailableException` → `unavailable`, other `StorageException` → `error`; `StorageNotFoundException` counts as `ok` — a 404 is an answer, not a failure), `docs/FUNCTIONAL_SPEC.md` §18 (`metrics.allowAnonymous`, default `false`) and §13 (`GET /metrics`, scope `ro` unless anonymous), `docs/DESIGN_SPEC.md` §13 (as built: which label values exist)

**Interfaces:** Produces `IPspsMetrics`; `GET /metrics` (Prometheus text format 0.0.4). Consumes the partition name from `PartitionConfig`.

- [ ] **Step 1: failing endpoint facts:** `GET /metrics` without a key answers `401`; with an `ro` key answers `200 text/plain; version=0.0.4` containing all seven metric families (each present at zero before any traffic, gauges included); with `metrics.allowAnonymous=true` it answers without a key; `/metrics` is not an S3 bucket (already reserved — assert `CreateBucket metrics` still answers `InvalidBucketName`).
- [ ] **Step 2: failing counter facts:** after a REST upload of 1000 bytes to partition `p1` and one download, `psps_transfer_bytes_total{direction="in",partition="p1"} 1000` and `{direction="out",partition="p1"} 1000`; a range download of 10 bytes counts 10; an aborted download counts what was written; `psps_requests_total{api="rest",route="/v1/files/content",status="200"}` increments; an S3 `PutObject` increments `{api="s3",route="PutObject",…}`; a share download is `api="share"`; **`No_label_carries_a_user_path_or_key`** — after requests to `/bucket/private-name.jpg`, `/v1/files/content?path=%2Fprivate-name.jpg` and `/s/<token>`, the scrape body contains none of `private-name`, the token, or `?`; a fault-injected `StorageUnavailableException` on a LocalFs partition increments `psps_provider_requests_total{provider="localfs",partition="p1",outcome="unavailable"}`.
- [ ] **Step 3: failing gauge facts:** `psps_partition_free_bytes{partition}` equals what `GET /v1/status` reports; `psps_jobs{kind,status}` reflects an enqueued job; `psps_upload_sessions_active` counts an open REST resumable session and drops after complete; `psps_part_buffer_bytes` is persisted + in-flight bytes from `PartBufferService`/`SumBufferedBytesAsync`. Gauges are computed on scrape with one query each (no per-request cost) and cached for 5 s so a fast scraper cannot hammer the index.
- [ ] **Step 4: implement.** `route` label: REST → the endpoint's `RoutePattern.RawText`; S3 → the resolved operation name (the router already resolves it for scope checks — expose it through `HttpContext.Items`/a feature); share → `/s/{token}`; unmatched → `unmatched`. Status label is the numeric code.
- [ ] **Step 5: ADR-0027** (metrics need `ro` by default because partition names and sizes are operator data; Prometheus supports `bearer_token`; the Caddyfile also hides `/metrics`). Update `deploy/README.md` with a Prometheus scrape snippet. Gate; commit `M11.6: Prometheus metrics at /metrics`.

---

## Task 7: hardening — headers, redaction proofs, transport tests, CI scans

**Files:**
- Create: `src/Psps.Server/Hosting/SecurityHeadersMiddleware.cs`, `tests/Psps.Server.Tests/Hosting/SecurityHeadersTests.cs`, `tests/Psps.Server.Tests/Logging/LogRedactionEnricherTests.cs`, `tests/Psps.Server.Tests/Logging/SecretsNeverLoggedTests.cs`, `.semgrepignore`, `docs/SECURITY.md` (threat model summary, what is and is not protected, how to report)
- Modify: `PspsServer.cs` (`AddServerHeader = false` in `ConfigureKestrel`; `SecurityHeadersMiddleware` right after `RequestIdMiddleware`; `ForwardedHeadersOptions.KnownProxies` refreshed from the live option or documented as restart-only — pick restart-only, log it, and say so in FS §18), `src/Psps.Server/Hosting/LogRedaction.cs` (walk `StructureValue`/`DictionaryValue`/`SequenceValue` recursively; redact by name at every depth; add `password`, `passphrase`, `credential` to the patterns), `tests/Psps.Server.Tests/TransportAndRestartTests.cs` (loopback pass, trusted-proxy pass, untrusted proxy refused, `X-Forwarded-Proto: https` from an untrusted peer is NOT honoured), `.github/workflows/ci.yml` (a `security` job), `docs/DESIGN_SPEC.md` §9.4 (as built: enricher not destructuring policy; global headers)

**Interfaces:** Produces `SecurityHeadersMiddleware`. No Core changes.

- [ ] **Step 1: failing header facts:** every REST, S3, health and error response carries `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`; no response carries `Server: Kestrel` (REST has no `Server` header; S3 keeps `Server: psps`); share responses keep their stricter set (`Content-Security-Policy: sandbox`, `Content-Disposition: attachment`) including on `401/404/429`; a JSON error envelope carries `Cache-Control: no-store`. HSTS is Caddy's (Task 5) — the app speaks plain HTTP and must not emit it; assert its absence. Run under `UseKestrel` for the `Server` fact (TestServer adds none).
- [ ] **Step 2: implement.**
- [ ] **Step 3: failing redaction facts:** `LogRedactionEnricher` unit tests — top-level `ClientSecret`, `refresh_token`, `Authorization`, `apiKey`, `Password` redacted; a destructured object `{ Name, SecretAccessKey }` has its nested secret redacted and `Name` kept; a dictionary with a `token` key redacted; a sequence of structures walked; a non-matching property (`Partition`) untouched. `SecretsNeverLoggedTests` (end to end, canary values): adding an S3 partition with a canary secret, creating an API key, creating an S3 credential, a request with `Authorization: Bearer <canary>`, a SigV4 request with a bad signature, an OAuth reauth completion with a canary code — none of the canaries appears anywhere in `Logs.TextSince(mark)`.
- [ ] **Step 4: implement** the recursive walk.
- [ ] **Step 5: transport facts** (above) — implement whatever fails.
- [ ] **Step 6: CI `security` job:** `dotnet list package --vulnerable --include-transitive` failing the job when any line reports a vulnerability (parse the output: grep `has the following vulnerable packages`); `semgrep scan --config p/csharp --config p/secrets --error` in the `semgrep/semgrep` container, with `.semgrepignore` for `tests/**` fixtures that intentionally hold fake secrets (list each by path, no blanket ignores); `actions/dependency-review-action@v4` on `pull_request` only. Run `dotnet list package --vulnerable --include-transitive` locally now and fix or record any finding (upgrade the central pin; an unfixable transitive finding gets a line in `docs/SECURITY.md`).
- [ ] **Step 7: `docs/SECURITY.md`.** Gate; commit `M11.7: security headers, recursive log redaction, transport tests, vulnerability and Semgrep scans in CI`.

---

## Task 8: release pipeline — multi-arch image and CLI binaries on tag

**Files:**
- Create: `.github/workflows/release.yml`, `.github/workflows/live.yml` (manual `workflow_dispatch`: the live suites with `PSPS_LIVE_*_CONFIG` from repository secrets — DS §14 "Live tests are a separate manual workflow"), `docs/adr/0028-cli-ships-self-contained-single-file.md`, `tests/Psps.Server.Tests/VersionTests.cs`
- Modify: `deploy/Dockerfile` (build stage `FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0`, `ARG TARGETARCH`, `ARG VERSION=0.0.0-dev`, `dotnet publish -a $TARGETARCH -p:Version=$VERSION -p:InformationalVersion=$VERSION`; OCI labels `org.opencontainers.image.source/version/revision`), `src/Psps.Cli/Psps.Cli.csproj` (a `Condition="'$(PublishSingleFile)'=='true'"` group: `SelfContained=true`, `IncludeNativeLibrariesForSelfExtract=true`, `EnableCompressionInSingleFile=true`, `DebugType=embedded`; no trimming), `Directory.Build.props` (`InformationalVersion` defaults to `$(Version)` so a `-p:Version=` override flows to both; keep `0.1.0` as the default), `README.md` (install section), `docs/IMPLEMENTATION_PLAN.md` M11 step 3 wording ("self-contained single-file" — ADR-0028)

**Interfaces:** Produces the release artefacts: `ghcr.io/<owner>/psps:<version>` + `:latest` (multi-arch manifest), `psps-<version>-win-x64.zip`, `psps-<version>-osx-arm64.tar.gz`, `psps-<version>-linux-x64.tar.gz`, `SHA256SUMS`, `openapi-v1.json` (from Task 9), `deploy-<version>.tar.gz` (`deploy/docker-compose.yml`, `Caddyfile`, `.env.example`, `README.md`).

- [ ] **Step 1: failing version fact:** `VersionTests.The_informational_version_is_overridable_at_build_time` — build `src/Psps.Cli` into a temp dir with `-p:Version=9.8.7` (a `dotnet build` subprocess — slow, so mark it `[Trait("Category","Release")]`; CI's main step and the gate exclude it with `--filter-not-trait Category=Release` added to their commands and to CLAUDE.md's command list, and the release workflow and Task 11 run it) and assert `dotnet psps.dll --version` prints `9.8.7` (strip any `+sha` suffix); a second fact in-process asserts `/v1/status` `version` equals the assembly's informational version (sans suffix).
- [ ] **Step 2: implement** the props change; verify locally: `dotnet publish src/Psps.Cli -c Release -r win-x64 -p:PublishSingleFile=true -p:Version=0.0.1-local -o <scratch>` produces one `psps.exe` (run it via its `.dll`-less single file only if policy permits; otherwise record that the apphost is blocked on this machine and rely on the linux-x64 build run under Docker: `docker run --rm -v <scratch>:/x mcr.microsoft.com/dotnet/runtime-deps:10.0 /x/psps --version`).
- [ ] **Step 3: Dockerfile cross-arch;** verify `docker buildx build --platform linux/amd64,linux/arm64 -f deploy/Dockerfile .` if buildx is available locally (else rely on CI and record).
- [ ] **Step 4: `release.yml`** on `push: tags: ['v*']`: job `test` (the CI gate, including Conformance with `PSPS_REQUIRE_DOCKER=1` and the `Category=Release` fact); job `image` (needs test; `docker/setup-qemu-action`, `docker/setup-buildx-action`, `docker/login-action` to ghcr with `GITHUB_TOKEN`, `docker/build-push-action` with `platforms: linux/amd64,linux/arm64`, `build-args: VERSION=${tag#v}`, tags `:version` and `:latest`, `permissions: packages: write`); job `cli` (matrix `win-x64`/`windows-latest`, `osx-arm64`/`macos-14`, `linux-x64`/`ubuntu-latest`; publish single-file; smoke `./psps --version` equals the tag version on each runner; archive); job `release` (needs image+cli; `SHA256SUMS`; `gh release create "$tag" --generate-notes` with all artefacts; `permissions: contents: write`). Validate YAML with `actionlint` if available (else record).
- [ ] **Step 5: `live.yml`** — `workflow_dispatch` with a `provider` choice input; runs `tests/Psps.Adapters.Live` and the Drive restart-resume fact with the matching secret; never on push.
- [ ] **Step 6: ADR-0028** (AOT refused: the CLI hosts `serve`, which pulls ASP.NET Core, EF Core, AWSSDK and Google.Apis — reflection-heavy and not AOT-clean; single-file self-contained gives one executable with no runtime prerequisite; cost if wrong: ~70–100 MB binaries instead of ~20 MB). Gate; commit `M11.8: tag-triggered release — multi-arch image, CLI single-file binaries, manual live workflow`.

---

## Task 9: docs — committed OpenAPI, README quick start, FS §20 coverage, release checklist

**Files:**
- Create: `docs/openapi/v1.json` (generated), `tests/Psps.Server.Tests/Docs/OpenApiDocumentTests.cs`, `docs/ACCEPTANCE.md` (FS §20 → test table), `docs/RELEASE.md` (release checklist), `tests/Psps.Server.Tests/Docs/AcceptanceTableTests.cs`
- Modify: `README.md` (quick start in five commands for Docker and for `dotnet run`; install from releases; links to `deploy/README.md`, `docs/ACCEPTANCE.md`, `docs/RELEASE.md`, `docs/SECURITY.md`, `docs/openapi/v1.json`; metrics section), `docs/FUNCTIONAL_SPEC.md` §20 (one line pointing at `docs/ACCEPTANCE.md`), `.github/workflows/release.yml` (attach `docs/openapi/v1.json` — coordinate: if Task 8 already references the path, only confirm)

**Interfaces:** Consumes `/openapi/v1.json` (already mapped, `AllowAnonymous`).

- [ ] **Step 1: failing OpenAPI facts:** `GET /openapi/v1.json` answers `200` JSON with `openapi` 3.x and at least the paths `/v1/status`, `/v1/files`, `/v1/uploads`, `/v1/partitions`, `/v1/shares`; no S3 catch-all route leaks into it (no path containing `{bucket}` or `{**key}`); the public share route `/s/{token}` IS present (it is public API) and carries no security requirement; every `/v1` operation carries the bearer security requirement (every `/v1` route requires a key — if the executor finds an `AllowAnonymous` `/v1` route, the fact follows the endpoint metadata, not this sentence); the served document equals `docs/openapi/v1.json` after JSON normalisation (sorted keys, whitespace ignored), and when they differ the failure message says `set PSPS_UPDATE_OPENAPI=1 and re-run to regenerate docs/openapi/v1.json`; with that variable set the test writes the file and passes.
- [ ] **Step 2: implement** — an OpenAPI document transformer adding the bearer scheme and a per-operation requirement derived from endpoint metadata (`AllowAnonymous` → none), `servers: [{url: "/"}]`, and `info.version: "v1"` (never the build version, so the committed file changes only when the API does). Generate the file; commit it.
- [ ] **Step 3: `docs/ACCEPTANCE.md`** — a table: scenario number, one-line summary, automated test(s) (paths from the audit: `Scenario1PlacementTests.cs`, `Scenario2RulesTests.cs`, `tests/Psps.S3Conformance/RcloneTests.cs`, `Scenario4ResumeTests.cs`, `Scenario5TrashTests.cs`, `tests/Psps.Server.Tests/DedupTests.cs`, `Scenario7DrainTests.cs`, `Scenario8RestoreTests.cs`, `Scenario9ScrubTests.cs`, `Scenario10ShareTests.cs`, `Scenario11RevokedGrantTests.cs`), what it scales down (e.g. scenario 1 at 1/64, scenario 4's size), and "manual" procedures (scenario 11's real-grant half in `docs/providers/gdrive.md`; scenario 3's `rclone mount`/`s3cmd` checks; the mixed-deployment runbook). `AcceptanceTableTests`: every test file path named in the table exists, and every scenario 1–11 has a row.
- [ ] **Step 4: `docs/RELEASE.md`** — the release checklist: gate green; Conformance green; Perf smoke green (numbers recorded); live suites run for every provider with credentials available (Drive, OneDrive, Dropbox, S3/R2) with results recorded, or the gap stated; manual `rclone mount` and `s3cmd` checks; `deploy/README.md` walked on a fresh VPS with the timing table filled; `dotnet list package --vulnerable` clean; OpenAPI regenerated; tag `vX.Y.Z`; verify the release artefacts and `docker run ghcr.io/…:X.Y.Z --version`.
- [ ] **Step 5: README.** Gate; commit `M11.9: committed OpenAPI document with a drift test, README quick start, FS §20 coverage table, release checklist`.

---

## Task 10 (stretch): S3 `UploadPartCopy`

**Files:**
- Modify: `src/Psps.Server/Api/S3/S3Router.cs` (dispatch `PUT ?partNumber&uploadId` WITH `x-amz-copy-source` → `UploadPartCopy`, scope `rw`), `src/Psps.Server/Api/S3/MultipartHandlers.cs` (or wherever `UploadPart` lives) , `src/Psps.Core/Services/UploadSessionService.Parts.cs` (a part whose content is a `DownloadService` range stream of the source — through the SAME `WritePartAsync` path, so ordering, buffering and hashing are unchanged), `docs/s3-api.md` and FS §14.2 (operation supported; `x-amz-copy-source-range`, the four `x-amz-copy-source-if-*` conditions → `412`), `docs/DESIGN_SPEC.md` §15 (Box and folder shares: post-v1, see ruling)
- Test: `tests/Psps.Server.Tests/S3/UploadPartCopyTests.cs`; conformance: extend `tests/Psps.S3Conformance` with an `aws s3api upload-part-copy` step (or rclone `copy` of an object above `--s3-copy-cutoff` set small, which rclone performs as multipart copy)

- [ ] **Step 1: failing facts:** copy parts 1–2 from two ranges of a source object then complete → the object's bytes and composite ETag match an equivalent `UploadPart` upload; the response is `<CopyPartResult>` with `ETag` and `LastModified`; a range beyond the source is `InvalidRange`; a missing source is `NoSuchKey`; `x-amz-copy-source-if-match` mismatch is `412`; parts sent out of order still go through the part buffer exactly as `UploadPart`'s do; an `ro` credential is refused.
- [ ] **Step 2: implement.** Step 3: conformance addition; run conformance (Docker). Gate; commit `M11.10: S3 UploadPartCopy`.

If this task is not reached or its review fails twice, record it as deferred in the M11 record; it is not an acceptance criterion.

---

## Task 11: acceptance, watch items, milestone record

**Files:**
- Modify: `docs/IMPLEMENTATION_PLAN.md` (M11 record: evidence per step, the carry list ticked, what stays open as post-v1), this plan's Acceptance table, `docs/RELEASE.md` (a filled copy of the checklist for this run as far as this environment allows)

- [ ] **Step 1: watch items.** Loop-run `Scenario5TrashTests` 20×; if the teardown lock recurs, fix in `PspsFactory` (await the host's background work before deleting the data dir) and add the fact. Record Task 4's `OneDriveListingTests` loop result.
- [ ] **Step 2: full gate** plus `Category=Perf` (Server.Tests) and `Category=Conformance` (S3Conformance, Docker) and `Category=Release`; record counts.
- [ ] **Step 3: run what the release checklist allows here** (compose dev profile up locally if Docker is present; live suites only with credentials — none have ever existed in this environment, so record the gap exactly as M7/M10 did).
- [ ] **Step 4: close the milestone.** Fill the Acceptance table; write the M11 evidence paragraph in the M10 style; list deferred minors; state post-v1 items (Box adapter, folder shares, and `UploadPartCopy` if Task 10 was not done). Gate; commit `M11.11: acceptance, watch items, M11 record`.

---

## Acceptance (filled by Task 11)

| Criterion (IP M11) | Evidence |
|---|---|
| Fresh VPS → working HTTPS proxy in < 15 min following `deploy/README.md` | |
| Compose stack + Caddy + dev seeding (step 1) | |
| Metrics, redaction tests, security headers, vulnerability scan + Semgrep in CI, dependency review (step 2) | |
| Multi-arch image on tag; CLI binaries win-x64 / osx-arm64 / linux-x64 (step 3) | |
| OpenAPI published, README quick start, FS §20 coverage table (step 4) | |
| Stretch: `UploadPartCopy` / Box / folder shares (step 5) | |
| Release checklist green (live tests, conformance, perf smoke) | |
| M10 carries closed | |
| Gate | |

## Rulings made while writing this plan (the executor's ledger records execution rulings)

- **Ruling: the M10 carries come first (Tasks 1–4).** Two are correctness defects a release must not ship: OneDrive grants die on the first restart after 90 days' uptime (rotation held in memory), and a case-only collision answers `502` after touching the provider instead of a clean `409`. Cost if wrong: the release work starts a few tasks later.
- **Ruling: a rotated refresh token is written back WITHOUT bumping `partitions.updated_at`.** `AdapterRegistry` keys its cache on `updated_at`; bumping it would rebuild the adapter that is mid-call with the new token, and a rebuild on every OneDrive refresh would churn leases. A targeted single-field update keeps the live adapter and makes the next process start read the new token. ADR-0026. Cost if wrong: one repository method that edits config without a version bump.
- **Ruling: the Core case guard reads the index, not the provider.** The index already knows every live sibling on the partition; a provider round-trip per move would be slower and still racy. The adapters' own refusal (M10) stays as the backstop. ADR-0025. Cost if wrong: a sibling that exists on the provider but not in the index (unimported) is caught only by the adapter backstop, answering `409` via the new `StorageConflictException` mapping.
- **Ruling: the folder lease is in-process, per adapter instance, in `LeasedAdapter`.** ps-ps is one process (ADR-0004), and every registry-issued adapter already passes through `LeasedAdapter`. An exclusive-lease timeout answers "not empty" because every caller of `DeleteFolderIfEmptyAsync` is best-effort. ADR-0024. Cost if wrong: an empty folder occasionally survives until the next cleanup.
- **Ruling: `PSPS_SEED_PARTITIONS` creates missing names on EVERY start and never modifies existing ones; a failing seed fails startup.** Compose restarts keep the variable set, so seeding must be idempotent by name; failing fast makes a broken dev stack obvious, and `depends_on: service_completed_successfully` orders MinIO before psps. Cost if wrong: a crash-looping container instead of a half-seeded one.
- **Ruling: `/metrics` needs an `ro` key unless `metrics.allowAnonymous=true`, and the Caddyfile hides it from the internet by default.** Partition names, sizes and traffic are operator data. ADR-0027. Cost if wrong: a Prometheus job needs a `bearer_token` line.
- **Ruling: HSTS is set by Caddy, not the app.** The app speaks plain HTTP on a private network (FS §12.4); an HSTS header from a plain-HTTP origin is meaningless and wrong in the `allowInsecure` dev case. Cost if wrong: an operator who fronts ps-ps with another proxy must add HSTS there (said in `deploy/README.md`).
- **Ruling: the CLI ships as self-contained single-file, not Native AOT.** It hosts `serve` (ASP.NET Core, EF Core, AWSSDK, Google.Apis), none of which is AOT-clean; IP M11 step 3 allows the fallback. ADR-0028. Cost if wrong: larger binaries.
- **Ruling: the committed `docs/openapi/v1.json` is the published OpenAPI document**, guarded by a drift test with an opt-in regenerate switch, and attached to each release. `info.version` is `v1`, not the build version, so the file changes only when the API does. Cost if wrong: one regenerate step when a route changes.
- **Ruling: Box and folder shares stay post-v1; `UploadPartCopy` is attempted as Task 10.** Box needs a live account this environment has never had, and folder shares are a new feature surface with its own spec work (DS §15 "first request"); `UploadPartCopy` is testable end to end with LocalFs and the conformance tools and rclone uses it for large server-side copies. Cost if wrong: one stretch task of work.
- **Ruling: the live suites, the VPS timing and the mixed-deployment runbook may close as recorded gaps**, exactly as M7 and M10 did, when no credentials or VPS exist in the executing environment. The release checklist says what must be run before a real tag. Cost if wrong: v1's headline evidence is produced after the commit.
