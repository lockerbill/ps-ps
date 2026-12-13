# M2 — Placement engine, rules, multiple partitions, quotas

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test` before every commit. Steps use checkbox syntax.

**Goal:** Replace M1's `SimplePlacement` with the real rule-based placement engine, reservations and headroom accounting, partition lifecycle fields (state, priority, tags, headroom, PATCH), runtime-tunable settings, and a health-check service that marks partitions `unreachable` and recovers them — so FS §20 scenarios 1 and 2 pass.

**Architecture:** DS §8.1 (pure `PlacementEngine` + `ReservationService`), DS §4.1 (startup reconciliation of reservations), DS §3.2 tables `placement_rules`, `reservations`, `jobs` (schema only; the runner arrives in M6), DS §5.3/§5.4 (breaker → `unreachable`), DS §12 (settings table overrides via `IOptionsMonitor`), FS §4, §5, §18.

**Tech Stack:** unchanged, plus `YamlDotNet` in `Psps.Cli` only (rules YAML per FS §5.3/§17). Pin the latest stable `YamlDotNet` in `Directory.Packages.props`.

**Spec:** FS §4.1–4.3, §5 (all), §13 (`/v1/rules*`, `PATCH /v1/partitions/{id}`, `/v1/partitions/{id}/health`, `/v1/config`, `/v1/status`), §15, §17 (`rules`, `config`, `partition set-state|tag|health`), §18, §20 scenarios 1–2; DS §3.2, §3.3, §4.1, §5.3, §5.4, §8.1, §12, §14; IP M2; ADR-0006.

## Global Constraints

- Same as M1 (pure Core, streaming, ordinal comparisons, warnings-as-errors, structured logging, no `TODO`).
- Never hold an index transaction across an adapter call. Reservations are created and released in their own short transactions.
- **Fallback happens only in the prepare step** (before the request body is read). After the body is being consumed, a capacity/availability failure returns `507`/`503` to the client after partition bookkeeping; no second attempt.
- Interim M2 semantics: jobs table exists but only the schema; health checks run in a hosted service (no `JobRunner` until M6). `used_bytes` accounting rules from M1 stay.
- Commit messages `M2.<step>: <what>` with the session trailers.

## Existing code you build on (read the real files; names are exact)

- `Psps.Core.Services.SimplePlacement` (to be deleted in Task 3), `UploadService.PutAsync` (prepare/temp/move/commit sequence), `NamespaceService`, `PartitionService`, `DownloadService`.
- Repositories in `Psps.Core.Abstractions.Index` and their `Psps.Index` implementations; `IUnitOfWork.RunInTransactionAsync`.
- `Psps.Core.Options.PspsOptions` (`PlacementOptions { DefaultHeadroomPercent, DefaultHeadroomBytes }`, `HealthOptions { Interval }`, …).
- `Psps.Server.PspsServer.BuildApp`, endpoint groups in `Psps.Server/Api/Rest/*`, `PspsExceptionHandler`, `StartupInitializer`.
- `Psps.Client.PspsClient`, `Psps.Cli` commands (`Commands/*`), `CliEnvironment`, `Program.RunAsync`.
- Test fakes: `tests/Psps.Core.Tests/Fakes/{InMemoryIndex, InMemoryAdapter, FakeAdapterFactory, FakeClock}`; `tests/Psps.Server.Tests/PspsFactory` (+ options), `Support/*`.

## Shared contracts (every task must match these exactly)

### Placement (DS §8.1, FS §5.3–5.5)

```csharp
namespace Psps.Core.Placement;
public sealed record PlacementRule(string Id, int Ordinal, string Name, bool Enabled, RuleMatch Match, IReadOnlyList<RuleTarget> Targets, RuleFallback Fallback);
public sealed record RuleMatch(string? PathPrefix, string? PathGlob, IReadOnlyList<string>? Extensions, long? MinSize, long? MaxSize);
public sealed record RuleTarget(string? Partition, string? Tag);          // exactly one non-null
public enum RuleFallback { MostFree, Fail }                                // JSON "most-free" | "fail"
public sealed record PartitionSnapshot(string Id, string Name, PartitionState State, IReadOnlyList<string> Tags, int Priority, long? CapacityBytes, long UsedBytes, long ReservedBytes, long HeadroomBytes, double HeadroomPercent)
{
    public long? FreeBytes { get; }   // capacity − used − reserved − headroom (headroom = max(HeadroomBytes, capacity·HeadroomPercent/100)); null when capacity unknown
    public static PartitionSnapshot From(Partition p);                      // capacity = CapacityOverrideBytes ?? CapacityBytes
}
public sealed record PlacementRequest(VirtualPath Path, long? Size, string? OverridePartition, string? ExcludePartitionId);
public sealed record Candidate(PartitionSnapshot Partition, long? FreeBytes);
public sealed record Rejected(PartitionSnapshot Partition, string Reason);   // "state readonly" | "free 1.1 GiB < 5.2 GiB" | "excluded" | "not a target of rule X" (only with fallback fail)
public sealed record PlacementResult(PlacementRule? MatchedRule, IReadOnlyList<Candidate> Candidates, IReadOnlyList<Rejected> Rejected);
public sealed class PlacementEngine
{
    public PlacementResult Choose(PlacementRequest req, IReadOnlyList<PartitionSnapshot> partitions, IReadOnlyList<PlacementRule> rules);
    public static IReadOnlyList<string> Validate(IReadOnlyList<PlacementRule> rules, IReadOnlyList<PartitionSnapshot> partitions);   // problems; unknown partition/tag names, fallback fail with empty targets, both/neither of partition/tag, invalid glob, minSize > maxSize, duplicate names, ordinal gaps are re-numbered not errors
}
public static class GlobMatcher { public static Regex ToRegex(string glob); /* cached; ** any depth, * within segment, ?, [...] */ public static bool IsMatch(string glob, string path); }
```
Algorithm (FS §5.4) exactly: (1) first matching enabled rule in ordinal order, else default (`Targets` empty, `MostFree`); override header → synthetic rule `{ targets:[partition], fallback: fail }` evaluated BEFORE the rule list (an override to a `readonly` partition → the caller maps to `PartitionReadOnlyException`; the engine reports `Rejected("state readonly")`). (2) Expand targets in order: partition target → that partition; tag target → all partitions with the tag sorted by free desc, priority desc, name ordinal; then if `MostFree` append every remaining Active partition sorted the same way; deduplicate keeping first. (3) Drop non-Active (reason `state <state>`), drop `ExcludePartitionId` (reason `excluded`). (4) If `Size` known drop `FreeBytes < Size` (reason `free X < Y` using IEC units with one decimal). Unknown capacity = unlimited. (5) Empty → `Candidates` empty (the caller throws `InsufficientStorageException` with `Details["rejected"]`). Rules with `MinSize`/`MaxSize` do not match when `Size` is null (FS §5.5). Extension match is case-insensitive on the last `.`-suffix of the name, without the dot.

### Reservations (DS §8.1, §3.3, §4.1)

```csharp
namespace Psps.Core.Domain;
public sealed class Reservation { public required string Id; public required string PartitionId; public long Bytes; public required string OwnerKind /* request|upload|job */; public string? OwnerId; public DateTimeOffset CreatedAt; }
namespace Psps.Core.Abstractions.Index;
public interface IReservationRepository
{
    /// Inserts the reservation and bumps partitions.reserved_bytes in one statement pair, only if
    /// (capacity − used − reserved − headroom) ≥ bytes (capacity null = unlimited). Returns false when the partition cannot take it (no row written).
    Task<bool> TryReserveAsync(Reservation r, long headroomBytes, CancellationToken ct);
    Task ReleaseAsync(string reservationId, CancellationToken ct);            // deletes + decrements; idempotent
    Task<IReadOnlyList<Reservation>> GetAllAsync(CancellationToken ct);
    Task<int> DeleteWhereAsync(string ownerKind, CancellationToken ct);       // used by reconciliation
    Task RecomputeReservedBytesAsync(CancellationToken ct);                    // partitions.reserved_bytes = Σ reservations.bytes
}
namespace Psps.Core.Services;
public sealed class ReservationService(IReservationRepository reservations, IPartitionRepository partitions, IOptionsSnapshot-free options accessor: IPspsSettings settings, IClock clock)
{
    Task<Reservation?> TryReserveAsync(Partition p, long bytes, string ownerKind, string? ownerId, CancellationToken ct);
    Task ReleaseAsync(Reservation r, CancellationToken ct);
    Task ReconcileAtStartupAsync(CancellationToken ct);   // drop owner_kind=request; drop upload/job owners whose rows are gone (M2: uploads/jobs tables exist but are empty — drop all non-request too for now, commented M3/M6); recompute
}
```
`IPspsSettings` is the runtime settings accessor (see Settings below). Headroom bytes for a partition = `max(p.HeadroomBytes, capacity·p.HeadroomPercent/100)` where a partition's own values default from `PlacementOptions.DefaultHeadroomBytes/Percent` at creation.

### Placement in the upload pipeline (FS §5.4 step 6, DS §6.1 step 4)

`UploadService.PutAsync` step 3–4 become: `PlacementEngine.Choose(request(path, size, override, exclude:null), snapshots, rules)`; for each candidate in order: `TryReserveAsync(request kind)` (false → next candidate, reason recorded), `adapters.GetAsync`, `EnsureFolderAsync(parent)`; on `StorageQuotaExceededException` → release, `partition.CapacityBytes = partition.UsedBytes` (capacity shrink until the next health check; write via `IPartitionRepository.UpdateAsync`), next candidate; on `StorageUnavailableException`/`StorageRateLimitedException` → release, mark `HealthOk=false`, `HealthError`, next candidate (the health service will set `Unreachable` when its breaker trips — in M2 the upload path only records the failure). All candidates exhausted → `InsufficientStorageException` with `Details["rejected"]` (every reason). Then the body is streamed (step 5): a `StorageQuotaExceededException` during the transfer → shrink capacity, delete temp, release, throw `InsufficientStorageException` (507); `StorageUnavailableException` → mark unhealthy, delete temp, release, rethrow (503 via ProviderError). After commit: release the reservation in the same transaction as `used_bytes += size` (extend `IReservationRepository.ReleaseAsync` to be callable inside `RunInTransactionAsync`). Response header `X-Psps-Partition` already exists.

`FaultyAdapter` (test helper in `tests/Psps.Adapters.Contract/Fakes/FaultyAdapter.cs`, public): decorator over any `IStorageAdapter` with `Func<string op, ProviderPath?, Exception?> FaultInjector`, `TimeSpan Latency`, and `long? TruncateReadsAt` (returns fewer bytes than the object has — used by M8 size-mismatch tests). `Psps.Server.Tests` uses it through a `FaultyLocalFsAdapterFactory : IStorageAdapterFactory` (`ProviderKind "localfs-faulty"`) registered in the factory via `PspsFactoryOptions.ExtraAdapterFactories`.

### Partition lifecycle (FS §4.1–4.3)

`PATCH /v1/partitions/{id}` body (all optional): `{ name?, state? ("active"|"readonly"|"disabled" — "draining" arrives in M8, "unreachable" is never settable → 400 Validation), priority?, tags?, headroomBytes?, headroomPercent?, capacityOverrideBytes? (null clears) }` → 200 partition JSON; bumps `UpdatedAt` (so the adapter registry re-creates the adapter). `POST /v1/partitions/{id}/health` (admin) → runs a health check now, returns the partition JSON. Partition JSON gains nothing new (fields already exist); `state` values now include `unreachable`.

### Rules API (FS §5.3, §13)

`GET /v1/rules` (ro) → `{ "rules": [ { id, ordinal, name, enabled, match: { pathPrefix, pathGlob, extensions, minSize, maxSize }, targets: [ { partition } | { tag } ], fallback } ] }`; sizes are integers (bytes) on the wire; the CLI accepts IEC suffixes. `PUT /v1/rules` (admin) replaces the whole list atomically (`{ "rules": [...] }` without ids; the server assigns `r_` ids and ordinals 0..n−1); validation problems → `400 RuleValidation` with `details.problems: [string]`. `GET /v1/rules/evaluate?path=&size=` (ro) → `{ matchedRule: {name}|null, candidates: [ { partition: {id,name}, freeBytes } ], rejected: [ { partition: {id,name}, reason } ] }`. Rules live in the `placement_rules` table (`IPlacementRuleRepository { GetAllAsync; ReplaceAllAsync(rules) }`), cached in memory by `IRuleStore` (Core) with invalidation on `PUT`.

CLI `rules list` (table), `rules export` (YAML to stdout, FS §5.3 shape: `- name:`, `enabled:`, `match:`, `targets:`, `fallback:`; sizes rendered as IEC strings like `5GiB`), `rules import <file>` (YAML → PUT), `rules edit` (export to a temp file, open `$EDITOR`/`%EDITOR%` (fallback `vi`/`notepad`), validate by PUT, loop on `RuleValidation` asking to re-edit when interactive), `rules test <path> [--size]` (prints matched rule and the ordered candidate table with free space and rejection reasons).

### Settings (FS §18, DS §12)

`settings` table already exists. `IPspsSettings` (Core): typed accessor with the runtime-tunable keys `trash.retention`, `placement.defaultHeadroomPercent`, `placement.defaultHeadroomBytes`, `dedup.mode`, `health.interval`, `upload.partBufferBytes`, `upload.sessionTtl`, `jobs.maxConcurrent`, `jobs.maxBytesPerSecond`, `index.snapshotSchedule`, `index.snapshotsToKeep`, `integrity.*`, `share.rateLimitPerMinute` — value = settings-table override if present else `PspsOptions` value. Implementation in Server: a `SettingsConfigurationSource/Provider` that loads the table into the configuration root at startup (keys mapped `trash.retention` → `Trash:Retention`) and reloads on `PATCH /v1/config`; `IOptionsMonitor<PspsOptions>` then reflects changes, and `IPspsSettings` reads from `IOptionsMonitor<PspsOptions>.CurrentValue`. `GET /v1/config` (admin) → `{ "trash.retention": "30.00:00:00", … }` flat map of the tunable keys with effective values and `"source": "default|file|setting"` per key (`{ key: { value, source } }`); `PATCH /v1/config` `{ "trash.retention": "P7D" }` validates each key (type, range) → `400 Validation` on unknown keys → writes `settings` rows → reloads. CLI `config get [key]`, `config set <key> <value>`.

### Health checks (FS §4.3, DS §5.3)

`HealthCheckService : BackgroundService` (Server) runs every `health.interval` (setting) and on demand (`POST /v1/partitions/{id}/health` and after any upload-path failure via an in-process `Channel<string partitionId>`): per partition (state ≠ Disabled) → `adapter.CheckHealthAsync` with a 30 s timeout → ok: `HealthOk=true, HealthCheckedAt, HealthError=null, AuthFailure=false`, refresh `CapacityBytes`/`ProviderUsedBytes` from the returned quota (only when `CapacityOverrideBytes` is null the reported capacity is authoritative; the M2 capacity-shrink is undone here), and if `State == Unreachable` → restore to the state recorded in `partition.Tags`? No: add column `previous_state` (nullable text) to `partitions` in the M2 migration; `Unreachable` restores `previous_state`. Failure: `HealthOk=false`, `HealthError`, consecutive-failure counter (in memory, per partition) ≥ 3 → `State = Unreachable` (`previous_state` saved); `StorageAuthException` → immediately `Unreachable` + `AuthFailure=true`. `DownloadService` already refuses `Disabled`/`Unreachable` with `PartitionUnavailable`.

### Jobs table (schema only, DS §3.2)

Migration adds `jobs` with every column from DS §3.2 and the `Job` domain class + `IJobRepository { GetByIdAsync; AddAsync; UpdateAsync; ListAsync(status?, kind?, cursor, limit) }`. No runner, no endpoints in M2 (M6). Health checks run in the hosted service (IP M2 step 6 allows this).

---

## Task 1: PlacementEngine, rules model, glob matcher, validation (pure)

**Files:** `src/Psps.Core/Placement/{PlacementModels.cs, PartitionSnapshot.cs, GlobMatcher.cs, PlacementEngine.cs, RuleValidation.cs}`; tests `tests/Psps.Core.Tests/Placement/{GlobMatcherTests.cs, PlacementEngineTests.cs, RuleValidationTests.cs}`.

- [ ] Table-driven tests (theory data) for every FS §5.4 branch: no rules → most-free order (free desc, priority desc, name); rule by prefix; by glob (`/photos/**/*.raw`, `*`, `?`, `[ab]`); by extension (case-insensitive); by size window; unknown size skips size rules and the free filter; tag expansion ordering; dedup keeping first; fallback `most-free` appends remaining Active; fallback `fail` yields only targets (rejected reasons for the rest); non-Active rejected with `state readonly`; exclusion; override → only that partition, readonly reported; capacity unknown = unlimited; headroom = max(bytes, percent); reasons formatted with IEC units; first matching rule wins (ordinal order, disabled skipped).
- [ ] Validation tests: unknown partition/tag → problem text names the rule; `fail` with empty targets; target with both/neither; invalid glob; minSize > maxSize; duplicate rule names.
- [ ] Implement; `GlobMatcher` caches compiled regexes in a `ConcurrentDictionary` (bounded at 1 000 entries: clear when exceeded).
- [ ] Gate; commit `M2.1: placement engine — rules model, glob matcher, candidate selection, validation`.

## Task 2: Index — migration for placement_rules, reservations, jobs, partitions.previous_state; repositories

**Files:** `src/Psps.Core/Domain/{Reservation.cs, PlacementRuleRow.cs?, Job.cs}` (store rules as one row per rule: `id, ordinal, name, enabled, match_json, targets_json, fallback` per DS §3.2; the Core `PlacementRule` record is the domain view — a small mapper in Index converts), `src/Psps.Core/Abstractions/Index/{IReservationRepository.cs, IPlacementRuleRepository.cs, IJobRepository.cs}`, `src/Psps.Core/Domain/Partition.cs` (+ `PreviousState`), `src/Psps.Index/Configurations/*`, `Migrations/<ts>_M2Placement.cs`, `Repositories/{ReservationRepository, PlacementRuleRepository, JobRepository}.cs`; tests in `tests/Psps.Index.Tests/{ReservationRepositoryTests, PlacementRuleRepositoryTests, JobRepositoryTests}.cs`; fakes updated in `tests/Psps.Core.Tests/Fakes/InMemoryIndex.cs`.

- [ ] Tests: `TryReserveAsync` succeeds/fails on the boundary (`capacity − used − reserved − headroom ≥ bytes`), concurrent 20 reservations against a small capacity never over-commit (real SQLite), `ReleaseAsync` idempotent, `RecomputeReservedBytesAsync`, `ReplaceAllAsync` is atomic and renumbers ordinals, job CRUD + list filters.
- [ ] Implement with a single conditional `UPDATE partitions SET reserved_bytes = reserved_bytes + @b WHERE id = @id AND (capacity IS NULL OR capacity − used_bytes − reserved_bytes − @headroom ≥ @b)` followed by the insert when 1 row affected (capacity = `COALESCE(capacity_override_bytes, capacity_bytes)`), all inside `BEGIN IMMEDIATE`.
- [ ] `dotnet ef migrations add M2Placement …`; gate; commit `M2.2: index — placement_rules, reservations, jobs tables; partitions.previous_state; repositories`.

## Task 3: ReservationService, placement in UploadService, fallback, startup reconciliation, FaultyAdapter

**Files:** `src/Psps.Core/Services/{ReservationService.cs, PlacementService.cs (wraps engine: loads snapshots + rules from IRuleStore, returns PlacementResult, throws InsufficientStorage/PartitionReadOnly/NotFound for overrides), RuleStore.cs (IRuleStore + cached impl)}`, `UploadService.cs` (replace `SimplePlacement`; delete `SimplePlacement.cs`), `NamespaceService.cs` (copy uses `PlacementService` only for … no: copy stays on the same partition — unchanged), `src/Psps.Server/Hosting/StartupInitializer.cs` (call `ReconcileAtStartupAsync` after migrations), `tests/Psps.Adapters.Contract/Fakes/FaultyAdapter.cs`, tests `tests/Psps.Core.Tests/Services/{ReservationServiceTests, PlacementServiceTests, UploadServiceFallbackTests}.cs`.

- [ ] Tests (fakes): prepare-step quota failure on the first candidate falls back to the second, releases the first reservation, shrinks the first partition's capacity to used; unavailable → next candidate + `HealthOk=false`; failure during the body → 507 (`InsufficientStorageException`) with no fallback, temp deleted, reservation released, capacity shrunk; success releases the reservation in the commit transaction and `ReservedBytes` returns to 0; reservations survive in the table between prepare and commit; `ReconcileAtStartupAsync` drops `request` reservations and recomputes; no candidate → `InsufficientStorageException` whose `Details["rejected"]` lists each partition with its reason; override to readonly → `PartitionReadOnlyException`; override unknown → `NotFoundException`.
- [ ] Gate; commit `M2.3: reservations, placement service, prepare-step fallback, startup reconciliation, FaultyAdapter`.

## Task 4: Rules API + evaluate + CLI rules (YAML)

**Files:** `src/Psps.Server/Api/Rest/RulesEndpoints.cs`, `Dto.cs` additions, `src/Psps.Client/PspsClient.cs` (+`Models.cs`: `RuleModel`, `RuleSetModel`, `EvaluateModel`), `src/Psps.Cli/Commands/RulesCommands.cs`, `src/Psps.Cli/RulesYaml.cs` (YamlDotNet mapping + IEC size parsing/formatting shared with `partition add --capacity`), `Directory.Packages.props` (+YamlDotNet), tests `tests/Psps.Server.Tests/RulesApiTests.cs`, `tests/Psps.Server.Tests/Cli/RulesCliTests.cs`.

- [ ] Tests: PUT/GET round trip; validation errors → 400 `RuleValidation` with `details.problems`; evaluate returns the matched rule and candidates for a 3-partition setup; `rules export` YAML matches the FS §5.3 shape (golden string), `rules import` of that YAML round-trips, `rules test /photos/a.jpg` output names the rule and lists candidates, `rules edit` with `EDITOR` set to a tiny script? (skip on CI: use `CliEnvironment.EnvironmentVariables["EDITOR"]` pointing at a command the test can satisfy — on Windows use `cmd /c copy <prepared>`; simpler: make `RulesCommands` take an `Func<string tempFile, Task<int>> EditorLauncher` on `CliEnvironment` (add member) and test the loop with a fake launcher).
- [ ] Gate; commit `M2.4: rules API, evaluate, CLI rules (list/export/import/edit/test)`.

## Task 5: Partition PATCH/state/tags/headroom, settings + /v1/config, status totals, CLI config/partition

**Files:** `src/Psps.Server/Api/Rest/{PartitionsEndpoints.cs, ConfigEndpoints.cs, StatusEndpoints.cs}`, `src/Psps.Server/Hosting/SettingsConfigurationProvider.cs`, `src/Psps.Core/Services/{PartitionService.cs (UpdateAsync), PspsSettings.cs (IPspsSettings)}`, client + CLI (`partition set-state|tag|show`, `config get|set`), tests `tests/Psps.Server.Tests/{PartitionPatchTests, ConfigApiTests}.cs`, `tests/Psps.Server.Tests/Cli/ConfigCliTests.cs`.

- [ ] Tests: PATCH each field; `state=unreachable` → 400; `state=readonly` makes uploads skip it (placement) while reads work; headroom change affects `rules/evaluate` free bytes; `GET /v1/config` shows sources; `PATCH /v1/config {"trash.retention":"P7D"}` → `GET` reflects `7.00:00:00` with `source: setting` and `IOptionsMonitor` sees it (assert via `rules/evaluate` after changing `placement.defaultHeadroomBytes`? headroom is per-partition at creation — instead assert via a new partition created after the change getting the new default); unknown key → 400; restart keeps the setting; `/v1/status` totals sum capacities/used/free across three partitions.
- [ ] Gate; commit `M2.5: partition PATCH/state/tags/headroom, runtime settings (/v1/config), status totals, CLI config`.

## Task 6: Health-check service, breaker → unreachable, recovery, on-demand check

**Files:** `src/Psps.Server/Hosting/HealthCheckService.cs`, `src/Psps.Core/Services/HealthService.cs` (the per-partition check logic, pure of hosting), `PartitionsEndpoints.cs` (`POST …/health`), client + CLI `partition health`, tests `tests/Psps.Core.Tests/Services/HealthServiceTests.cs` (fakes: 3 failures → Unreachable with previous_state saved; success → restored; auth failure → immediate + AuthFailure; quota refresh; override capacity not overwritten), `tests/Psps.Server.Tests/HealthTests.cs` (FaultyLocalFs partition: force failures via the injector, call `POST /health` three times → `unreachable`, download → 503 `PartitionUnavailable` naming the partition, clear the fault, `POST /health` → `active` again; `health.interval` set to 1 s via `ExtraConfig` and the background loop observed to flip state within 5 s).
- [ ] Gate; commit `M2.6: health-check service — breaker to unreachable, auto-recovery, on-demand check`.

## Task 7: Acceptance — FS §20 scenarios 1 and 2, kill-restart reservations

**Files:** `tests/Psps.Server.Tests/Acceptance/{Scenario1PlacementTests.cs, Scenario2RulesTests.cs, ReservationRestartTests.cs}`.

- [ ] Scenario 1: three LocalFs partitions with capacities 1 GiB, 2 GiB, 5 GiB (use `PartitionCapacityBytes` per partition via `AddLocalFsPartitionAsync(name, capacity)`), no rules, upload 30 files of 200 MiB? Too slow/large for a unit run → scale by 1/64 (capacities 16/32/80 MiB, files 3.125 MiB × 30 = 93.75 MiB; headroom set to 512 KiB / 2 % via PATCH) — assert no partition exceeds capacity − headroom, fuller partitions used last (the first uploads land on the 80 MiB one), and `/v1/status` totals equal the sums. Document the scaling in the test.
- [ ] Scenario 2: partition named `gdrive-bill` (LocalFs) + two others; rule `/photos/** → gdrive-bill`; upload `/photos/a.jpg` → lands on `gdrive-bill` (`X-Psps-Partition`); `rules test /photos/a.jpg` output names the rule; fill `gdrive-bill` to headroom → next photo upload falls back to most-free and the header shows the fallback.
- [ ] Reservation restart: start an upload whose body stalls (a stream that blocks after the first chunk), observe `reserved_bytes > 0` via `/v1/partitions`, dispose the factory (kills the server mid-upload), `RestartAsync` over the same dir → `reserved_bytes == 0` and no `.psps-upload-*` file remains? (the temp file may remain until M6's cleanup job — assert only reserved bytes; note the temp file.)
- [ ] Update the acceptance table below; commit `M2.7: acceptance — scenarios 1 and 2, reservation reconciliation after restart`.

## Acceptance (fill in at the end)

| Criterion | Result |
|---|---|
| FS §20 scenario 1 (three partitions, 30 uploads, headroom respected, fuller last, totals) | Pass (scaled 1/64) — `Acceptance/Scenario1PlacementTests`: all 30 uploads 201, per-partition `used ≤ capacity − headroom`, observed `X-Psps-Partition` sequence equals a greedy most-free simulation with the server's formula, totals exact; 2.8 s |
| FS §20 scenario 2 (rule → gdrive-bill, rules test, fallback header) | Pass — `Acceptance/Scenario2RulesTests`: first photo on `gdrive-bill`, CLI `rules test` names the rule and lists it first, after filling to headroom the next photo lands elsewhere; 2.1 s |
| `rules test` matches the engine | Pass — `rules test` and `GET /v1/rules/evaluate` call the same `PlacementEngine.Choose`; `RulesCliTests`/`RulesApiTests` |
| Kill mid-upload + restart → `reserved_bytes` = 0 | Pass — `Acceptance/ReservationRestartTests`: reservation visible mid-body (8 MiB), restart over the same data dir, `reservedBytes == 0` from startup reconciliation; one `.psps-upload-*` temp remains until M6's cleanup job; 7.3 s |

Gate at close: 708 tests, 0 failed, 0 skipped, 0 warnings (2026-09-04).

## Rulings made during execution (controller decisions, in order)

- | T4 | YamlDotNet added to Cli only | Ruling: allowed — FS §5.3/§17 mandate YAML for rules; API stays JSON — cost: one CLI dependency |
- | T5 | ReservationService ctor mentions "IOptionsSnapshot-free options accessor: IPspsSettings" — awkward wording | Ruling: ReservationService takes IPspsSettings (Core interface, Task 5 defines it; Task 3 defines the interface stub with the two placement keys and Task 5 completes it) — cost: interface grows in T5 |
- | T7 | Scenario 1 scaled by 1/64 (capacities 16/32/80 MiB, 30 × 3.125 MiB files) | Ruling: scaled scenario is acceptable for the automated test; IP wording is 1/2/5 GiB — a comment documents the scaling — cost if wrong: none (ratios preserved) |
- | T3 self | "copy uses PlacementService only for … no" wording | Ruling: CopyAsync stays on the source partition (FS §5.1 copy never triggers placement) |
- Task 3: Ruling: RuleStore split into singleton RuleCache + scoped RuleStore (Core has no DI abstractions) — cost: two small types instead of one.
- Task 3: Ruling: PartitionsEndpoints accepts any provider registered in IAdapterRegistry.Factories (was: localfs only) — this is the intended M2+ rule.
- Task 2: review Approved; Important (documentation): repositories taking IUnitOfWork is a new precedent. Ruling: allowed for operations needing intrinsic multi-statement atomicity; documented in DS §4 (commit above) — cost: none.
- Task 3: Ruling: systemic fix — PartitionRepository.UpdateAsync must never write the counter columns (used_bytes, reserved_bytes): mark them unmodified so every service path (PATCH, health, failure bookkeeping) is safe; counters change only via AdjustUsedBytesAsync and the reservation repository. Plus a narrow IPartitionRepository.RecordHealthAsync(id, ok, error, checkedAt, shrinkCapacityToUsed) using ExecuteUpdate for the upload failure path so state/name/tags are not touched either. Fake gets the same semantics. Cost if wrong: none (counters were never meant to be set through UpdateAsync).
- Task 3: Ruling: RuleCache gets a version counter (publish-if-unchanged) — include in fix round 1 (cheap, durable failure mode otherwise).
- Task 5: Ruling: IStorageAdapterFactory gains a default-interface ValidateConfig(JsonObject) hook (LocalFs requires an absolute path) — small DS §5 extension; document in DS §5 when Task 5 lands.
- Task 5: Ruling: settings-table configuration source is registered last (overrides env/file per FS §18); tests in-memory config (configure callback) still wins over settings rows.
- Task 6: Ruling: HealthService is scoped with a singleton HealthState for failure counters; RecordHealthAsync gains authFailure; new narrow IPartitionRepository.SetStateAsync; HealthCheckTrigger (Channel) lives in Core — cost: two more small Core types.
- Task 6: review Approved; Important needing ruling: on-demand trigger after a quota failure undoes the FS §5.4 capacity shrink within seconds. Ruling: quota-exceeded failures do NOT request an on-demand check (shrink holds until the periodic check); availability/rate-limit/auth failures still do — cost if wrong: a partition that recovers capacity is re-offered only after health.interval (5 min default), which is exactly FS §5.4's wording.
- Task 7: first implementer stalled waiting on a background monitor and was stopped; three acceptance files left uncommitted. Controller verified Scenario1/2 pass alone; ReservationRestartTests hangs (app disposal vs blocked request). Fresh implementer (opus) dispatched to finish. Ruling: EF Core command logging → Warning (M2.7.1).
- Ruling: I1 via new partitions.capacity_shrunk_bytes (effective capacity = min(override ?? reported, shrunk); cleared on a successful health check) — DS §3.2/FS §5.4 updated — cost if wrong: one nullable column and a helper.
- Ruling: I2 — UpdateAsync also excludes CapacityBytes, ProviderUsedBytes, CapacityShrunkBytes, Health*, AuthFailure; State/PreviousState stay writable (documented residual race) — cost: none.
- Ruling: I3 — auth failures recorded (+trigger) but never fallback candidates — cost: none.
- Fix wave committed (b4496dd, 840/840 green, gate green). Deviation accepted as Ruling: reservation SQL uses a third COALESCE so MIN never sees NULL — matches the C# helper. Note: FaultyAdapterControl.Reset cannot clear faults on an already-cached adapter (test-infra limitation; M3 Task 3 may address). Scoped re-review dispatched (opus).

## Deferred minors carried forward

- Task 1: minor (deferred): double headroom math (exact below 2^53); cache-cap check not atomic; black-box cache test; theory rows without reason text; empty extensions array treated as no restriction (untested)
- Task 1: minor (deferred): unterminated-glob problem text names the glob twice
- Task 2: minor (deferred): COALESCE repeated in TryReserve SQL; ReplaceAllAsync atomicity test only shows old rows gone
- Task 3: minor (deferred): FaultyAdapter session wrapping (M3 needs it); doc null-path ops; double release; commit-failure release test; rate-limited mid-body test; FallbackTests premise assert in 2nd case
- Task 4: minor (deferred): YAML plain-scalar '-' leading char not quoted; no direct RulesYaml.Parse robustness unit tests
- Task 4: minor (deferred): EditorCommandLine escaped-quote handling undocumented; rounding change (AwayFromZero) untested; production editor failure path untested end-to-end
- Task 5: minor (deferred): LocalFs IsPathRooted vs IsPathFullyQualified; config PATCH writes not transactional; GET /v1/config source can misreport when the test in-memory source pins a tunable; urls written into every provider; settings source lives in Server not Index; rename allows id-shaped names; Optional<T> positional ctor; no >32-char tag test
- Task 6: minor (deferred): FallbackTests faults OpHealth too (implicit coupling); double increment sweep-vs-on-demand race; stale snapshot state in long sweeps; unbounded trigger channel; FS §4.3 exponential backoff is adapter-level (M4+ Polly)
- Task 7: review Approved. minor (deferred): ShutdownTimeout=5s global to the test factory (perf test safe but uncommented); two WaitAsync calls not on TestContext token; temp-file note discarded instead of logged
- Task 6: minor (deferred): HealthCheckTrigger.TryRead is test-only public surface

## Final review

- Whole-milestone review (opus) found 3 important cross-cutting items (capacity shrink ignored under an override, PATCH able to revert health columns, auth failures on the upload path unrecorded); all fixed in `M2.8` (840 tests) and verified by a scoped re-review (6/6). The reservation SQL deviates from the ruling text (third `COALESCE` argument) because `MIN(NULL, x)` is NULL in SQLite — approved.
- Residuals for M3+: `StorageAuthException`/quota/availability errors thrown by `adapter.MoveAsync` at the commit seam get no partition bookkeeping (M3 Task 4 refactor); `FaultyAdapterControl.Reset` cannot clear faults on an already-cached adapter (clear the injector in place instead); server `FallbackTests` determinism rests on the 5-minute default sweep interval; rule targets dangle silently after a partition rename; `GET /v1/config` `source` for unparseable rows; config PATCH not transactional; cron validation at M6; `Cache=Shared` ADR at M6.
