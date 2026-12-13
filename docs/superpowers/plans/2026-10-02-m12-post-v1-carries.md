# M12 — Post-v1 carries

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf --filter-not-trait Category=Release` before every commit (run test assemblies as `dotnet <assembly>.dll` when `dotnet test` reports "zero tests ran" under concurrency; see the memory note on blocked apphost exes). Steps use checkbox syntax. Conformance (`tests/Psps.S3Conformance`, needs Docker) is re-run for Task 6, which touches the S3 surface, and in Task 9. Live suites are run by hand only when credentials exist; none exist in this environment. Never run `find /` or any whole-disk search in a shell.

**Goal:** close every carry in the M11 record's "**Carries after M11 / post-v1.**" list (`docs/IMPLEMENTATION_PLAN.md` lines 483–546) that can be closed without a real cloud account, a VPS or a GitHub remote. Two of them are correctness defects worth a release note: a rotated refresh token can still overwrite a reauth's fresh grant (ADR-0026 point 4 only narrows the window), and a `PATCH` racing a write-back can roll the stored token back. The rest are smaller defects, missing facts, doc drift and release-pipeline hygiene.

**Architecture:** No new projects. Every change lands in an existing project. Core gains one small internal class (`CaseGuard`, extracted from `NamespaceService`) and one optional abstraction (`IOpenUploads`); the Index gains two narrow `PartitionRepository` writes; the server gains a scoped `IOpenUploads` and nothing else structural. Workflow edits are validated with `actionlint` and a local replay, never by a GitHub run.

**Tech Stack:** .NET 10 / C# 14, ASP.NET Core minimal APIs, EF Core + SQLite (`json_set`, `json_extract`), prometheus-net 8.2.1, `Microsoft.Extensions.TimeProvider.Testing` (already referenced by `tests/Psps.Adapters.Contract`), xunit.v3, FluentAssertions 7, Docker Compose, Caddy 2, GitHub Actions YAML (`actionlint`).

**Spec:** FS §7, §13, §14.2–14.3, §15, §18; DS §5.2, §5.4, §7.3–7.5, §9.1, §12, §13; ADR-0015, ADR-0024, ADR-0025, ADR-0026, ADR-0028, ADR-0029; `docs/IMPLEMENTATION_PLAN.md` M11 record ("Carries after M11 / post-v1").

## Global Constraints

- Same as M1–M11: `Psps.Core` references no ASP.NET, no EF Core, no provider SDK and no metrics library; never buffer a whole file; files stored as-is under `<root>/` (ADR-0002, ADR-0009); only the FS §7 list deletes a provider object (nothing here adds a path to it; Task 3 makes one of them delete LESS); secrets encrypted at rest, never logged, never returned; warnings as errors; nullable; all I/O async with `CancellationToken` last; no `TODO` without an issue reference.
- Multipart parts are forwarded and hashed strictly in order (DS §6.2). Task 6 changes what `UploadPartCopy` reads BEFORE the part pipeline, never the pipeline.
- Metric names and labels stay exactly DS §13's. No label carries a path, key, token or query.
- Every spec deviation updates the spec and adds `docs/adr/00NN-<slug>.md` in the same commit. Next free ADR number: **0030**. Numbers are taken in task order (expected: 0030 Task 1, 0031 Task 2, 0032 Task 3, 0033 Task 5, 0034 Task 6). A task that turns out to need none does not take one; the next task takes the next free number and fixes every cross-reference, as M11's ledger ruling R8 did. A superseded ADR is not rewritten: its status line gains "Amended by ADR-00NN (M12)" and nothing else.
- Commit messages `M12.<task>: <what>` with the session trailers; implementers stage only their own paths by name and run `git status` before committing. `psps.excalidraw` at the repo root and `.claude/` are the user's untracked files: never stage, move, delete or name them in a committed file (Task 7 removes the one place that does).
- Workflow files are edited and checked with `actionlint` (and `docker run --rm -v "$PWD:/repo" -w /repo rhysd/actionlint:latest` if no binary is on PATH). Nothing in this milestone claims a workflow has run on GitHub.

## Review Focus

1. **A rotation from a superseded adapter never lands.** After a reauth commits, the old adapter's in-flight rotation must be refused by the database, not by the retirement race, and the stored config must be the reauth's. → Task 1, `RefreshTokenWriteBackTests.A_rotation_after_a_reauth_commit_is_refused_before_the_old_adapter_is_retired`.
2. **A PATCH never rolls a written-back token back.** A `PATCH` whose row was read before a write-back must leave the written-back ciphertext in `config_json`. → Task 1, `PartitionRepositoryTests.UpdateAsync_from_a_stale_read_never_rolls_back_a_written_back_secret`.
3. **The between-request gap is closed, not just documented.** An empty-folder delete that lands between two part requests of an open REST/S3 upload must leave the folder, and must not call the inner adapter. → Task 3, `LeasedAdapterFolderLeaseTests.A_delete_between_two_requests_of_an_open_upload_leaves_the_folder`.
4. **Migration meets the case guard, and a drain survives it.** A drain whose target partition holds a case sibling of a blob's path must skip that blob with a Warning and finish the rest, never fail the job and never copy a byte. → Task 2, `DrainJobTests.A_blob_whose_target_holds_a_case_sibling_is_skipped_and_copies_nothing`.
5. **A copy source that vanishes mid-request.** A source purged while the copied part waits for the upload lock must answer `404 NoSuchKey` naming the SOURCE, and must never open the provider. → Task 6, `UploadPartCopyTests.A_source_purged_while_the_part_waits_is_NoSuchKey_and_reads_nothing`.

---

## Carried into M12 (from `docs/IMPLEMENTATION_PLAN.md`, M11 record, "Carries after M11 / post-v1")

Each in-scope carry maps to exactly one task:

**Refresh-token write-back → Task 1**
1. Write-back compare-and-swaps on the `updated_at` the adapter was built from, closing the PATCH roll-back race and the reauth window (ADR-0026 point 4).
2. The real OneDrive/Dropbox factory `PersistSecret` wiring is untested.
3. Two duplicated `RotationWriteBack` helpers.
4. `DropboxAdapterFactory.ConfigSchema` hard-codes `appKey`/`appSecret` instead of `OAuthClientFields.For("dropbox")`.
5. Wrong comment at `PartitionRepository.cs:148`.
6. The delete-race fact checks only rendered messages.
7. The identifier rule is duplicated in `InMemoryIndex`.

**Case guard → Task 2**
8. A dedup reference copy is refused (safe), but ADR-0025's rationale is wrong.
9. `OccupiesPartitionAsync` assumes the node name equals the provider name (false positives only).
10. The guard walks every ancestor × partition.
11. `IsCaseSensitiveAsync` logs an adapter-build failure at Debug.
12. OneDrive and Dropbox `EnsureExactSpelling` are written differently.
13. Drive `StatAsync` lacks the exact-over-older preference (false `409`).
14. `NfcTests` relies on a decomposed literal; `Nfc.Of`'s doc overclaims.
15. `StorageConflictException` → `409` hard-codes `retryable:false` (a OneDrive `423` lock is often transient).
16. Trash restore-to-path and rescan/migrate are guarded only by the adapter backstop.

**Folder lease → Task 3**
17. The between-request gap of a multi-request upload (state it; closing it needs callers to consult `uploads`).
18. No `SessionState` envelope test with a JSON adapter state.
19. The fast path grants a lease with an already-cancelled token.

**OneDrive/Dropbox HTTP → Task 4**
20. `TimedGate` `Arm`/`Dispose` unsynchronised; `Arm` in `finally` arms on a failed serialisation.
21. Some facts wait on real 200–300 ms delays instead of fake time.
22. Slow-body facts cover fragment/append only; upload-session paths lack end-to-end bounded-body facts.
23. `TimedGate.Armed` and `OneDriveUploadSession.Send` do not take `CancellationToken` last.
24. Stale comments (`SendWithResponseWaitAsync`, `UploadSession.Send`, `SendAsync`) and the DS §7.4 double colon.
25. The drive-probe error cap is the default.
26. `Directory.Packages.props` whitespace nits.

**Metrics → Task 5**
27. `MeteredAdapter.OutcomeOf` counts every `OperationCanceledException` as a caller cancel.
28. `MetricsAccessHandler` re-implements the scope check.
29. `StateGaugesCollector` uses `TimeProvider`, not `IClock`.
30. No HEAD-counts-0-bytes fact; gauge single-flight untested.
31. A `ListAsync` consumer exception is recorded as `ok`.
32. A renamed or removed partition keeps its counter series until restart.
33. A part can be counted twice in the part-buffer gauge for a moment.

**UploadPartCopy → Task 6**
34. `DownloadService.OpenAsync`'s "re-check" re-reads nothing (a purged source answers a provider NotFound).
35. The Core XML doc overclaims.
36. No zero-byte-source or mid-copy-failure retry facts.
37. A missing source bucket answers `NoSuchKey`, for parity with `CopyObject`.

**Deploy and hardening → Task 7**
38. `pgsty/*` images pinned by tag, not digest, and not named in the runbook's dev section.
39. FS §18 should say seeds are for dev or throwaway credentials (`docker inspect` shows the environment).
40. The dev profile sends HSTS on `localhost`.
41. The dev seed interpolates the MinIO credentials into JSON unescaped.
42. `psps.excalidraw` is named in `Dockerfile.dockerignore`.
43. `TRUSTEDPROXIES__1` is inert with the `0.0.0.0` listener, but the Compose comment reads as if it acts today.
44. Semgrep only partly parses primary constructors (note in `docs/SECURITY.md`).
45. `An_s3_add_refused_by_the_health_check_logs_no_secret` lacks an empty-log guard.
46. A Compose IPv6 comment is stale.

**Release and docs → Task 8**
47. The `v*` tag trigger is too broad.
48. The release gate omits the `security` job and an image smoke run.
49. The Release fact ignores the publish exit code.
50. A csproj comment says single-file applies to the Docker image.
51. Referenced projects' pdbs are not embedded.
52. README libicu and latest-URL gaps.
53. Actions pinned by tag, not SHA.
54. The deploy tarball has no top-level folder.
55. The owner step and `matrix.rid` are interpolated into `run:`.
56. The OpenAPI `SortedSet` tag order would collapse two tags with the same name.
57. A `PSPS_UPDATE_OPENAPI=1` regenerate on Windows writes CRLF.

**Out of scope** (recorded again in the M12 record; nothing here can close them):
- **Box adapter** (DS §7.7): a post-v1 feature, needs a live Box account and the user's decision to build it.
- **Folder shares** (FS §10 shares one file; DS §15): a new feature surface with its own spec work; the user's decision.
- **`compose-smoke` with `enable_ipv6` on `ubuntu-latest`**: only a GitHub-hosted run can verify it; there is no remote.
- **Every "Live-only open question"** (Graph `nameAlreadyExists` on `conflictBehavior: fail` move/copy, case-only rename and `move_v2`, `503` always carrying `Retry-After`, SharePoint `parentReference` shape, mtime `PATCH` sticking on SharePoint, zero-byte OneDrive session completion, the `202` `nextExpectedRanges` start check, the Dropbox 320 MiB round trip, rotation write-back across a real Entra rotation and restart, Drive `name = '…'` case matching, loopback redirect URIs on real Entra/Dropbox registrations, real IPv6 client addresses through Caddy on Linux Docker 27+, the `macos-14` runner's architecture): each needs a real provider account, a Linux VPS or a GitHub run.

**Carries checked and found closed** (no task): the "state it" half of carry 17 is already done. ADR-0024 says it under "The lease covers a session object, not a whole upload" (`docs/adr/0024-folder-scoped-lease-for-empty-folder-deletes.md:98–103`), and DS §5.2 ends with the same sentence (`docs/DESIGN_SPEC.md:272`), both from the final-review wave `ce71809`. Task 3 does the other half: it closes the gap.

## Existing code the tasks build on (read these, do not re-derive)

- Write-back: `src/Psps.Core/Adapters/AdapterRegistry.cs` (`BuildAsync` 112–135 binds `PersistSecret` with the partition it was built from; `PersistSecretAsync` 141–159, the `IsRetired` skip; `CacheKey` 204 `{Id}:{UpdatedAt.UtcTicks}`), `src/Psps.Core/Adapters/IPartitionSecretWriter.cs` (one method, 13), `src/Psps.Server/Hosting/ScopedPartitionSecretWriter.cs` 17–41 (scope per call, Warning on any failure), `src/Psps.Core/Services/PartitionService.cs` (`CapturePreflightSecret` 193–213, `PersistSecretAsync` 223–241, PATCH `UpdateAsync` 329–491, `partition.UpdatedAt = clock.UtcNow` 453), `src/Psps.Core/Services/PartitionService.OAuth.cs` (`CompleteReauthAsync` 84–115 writes the whole row through `partitions.UpdateAsync` at 112), `src/Psps.Index/Repositories/PartitionRepository.cs` (`UpdateAsync` 39–54 excludes health/quota columns but NOT `ConfigJson`; `UpdateConfigFieldAsync` 146–169, raw `json_set`, wrong comment 146–149), `src/Psps.Index/Configurations/PartitionConfiguration.cs:40` (`updated_at` stored as unix ms), `src/Psps.Core/Abstractions/Index/IPartitionRepository.cs:95`, `tests/Psps.Core.Tests/Fakes/InMemoryIndex.cs` 482–500 (the duplicated identifier rule), `src/Psps.Adapters.OneDrive/OneDriveAdapterFactory.cs` (`RotationWriteBack` 150–151; probe 138–146 passes `DefaultMaxErrorBodyBytes` at 142), `src/Psps.Adapters.Dropbox/DropboxAdapterFactory.cs` (schema 34–40, `RotationWriteBack` 89–90), `src/Psps.Core/Abstractions/Storage/OAuthClientFields.cs` (`For`, 32), `src/Psps.Core/Abstractions/Storage/PartitionConfig.cs`, `tests/Psps.Server.Tests/Fakes/RotatingOAuthAdapterFactory.cs:194` (a third copy of the write-back lambda), `tests/Psps.Server.Tests/Partitions/RefreshTokenWriteBackTests.cs` (delete-race fact 128–155 asserts on `WarningsSince` only), `tests/Psps.Index.Tests/PartitionRepositoryTests.cs` 432–505, `tests/Psps.Adapters.Contract/OneDrive/OneDriveTestClient.cs` (`Factory` 123, `Partition` 136, `WithToken` 161) and `tests/Psps.Adapters.Contract/Dropbox/DropboxTestClient.cs` (same helpers).
- Case guard: `src/Psps.Core/Services/NamespaceService.cs` (move guard 191–199, copy guard 288–290 with the wrong rationale comment, `EnsureNotACaseOnlyFolderRenameAsync` 655–672, `EnsureNoCaseSiblingOnPartitionsOfAsync` 679–710, `EnsureNoCaseSiblingAsync` 727–774, `IsCaseSensitiveAsync` 780–792 logging at Debug 789, `OccupiesPartitionAsync` 796–806), `src/Psps.Core/Services/BlobService.cs` (`PromoteAsync` 468–516 moves the object onto the reference holder's path: the real reason a reference copy must be guarded), `src/Psps.Core/Services/TrashService.cs` (`RestoreAsync` 202–), `src/Psps.Core/Services/BlobMigrator.cs` (`MigrateAsync` 71–; holder/destination 107–132, reservation 117), `src/Psps.Core/Jobs/Handlers/DrainJob.cs` (`IsSkippable` 212–219), `src/Psps.Core/Jobs/Handlers/RebalanceJob.cs` (`IsSkippable` 136–144), `src/Psps.Server/Hosting/PspsExceptionHandler.cs:109`, `src/Psps.Adapters.OneDrive/OneDriveErrors.cs:465–467` (`423` → `StorageConflictException`), `src/Psps.Adapters.OneDrive/OneDriveAdapter.cs` (`EnsureFolderAsync` 431–461 `foreach`, `EnsureExactSpellingAsync` 466–475), `src/Psps.Adapters.Dropbox/DropboxAdapter.cs` (`EnsureFolderAsync` 302–330 `for`, `EnsureExactSpellingAsync` 335–344), `src/Psps.Adapters.GoogleDrive/FolderIdCache.cs` (`FindChildAsync` 65–71 takes the oldest of ALL matches; `ResolveSegmentAsync` 173–224 already prefers an exact spelling), `src/Psps.Adapters.GoogleDrive/GoogleDriveAdapter.cs` (`StatAsync` 147–168), `src/Psps.Core/Paths/Nfc.cs`, `src/Psps.Core/Paths/ProviderPath.cs` (`Parse` normalises at 45; the record constructor does not), `tests/Psps.Core.Tests/Paths/NfcTests.cs`, `tests/Psps.Core.Tests/Services/CaseGuardTests.cs` (`ServiceTestHarness`), `tests/Psps.Core.Tests/Fakes/CapturingLogger.cs`, `docs/adr/0025-case-only-collisions-answer-409.md` (point 2, lines 38–40; point 5, 55–58).
- Folder lease: `src/Psps.Core/Adapters/FolderLeases.cs` (`AcquireSharedAsync` 47–75: the `keys.Length == 0` and open-chain paths never look at `ct`; `TryAcquireExclusiveAsync` 81–), `src/Psps.Core/Adapters/LeasedAdapter.cs` (`DeleteFolderIfEmptyAsync` 318; session wrapper `Serialize` 484; `SessionState` 532–578), `src/Psps.Core/Abstractions/Index/IUploadRepository.cs` (`ListByPartitionAsync` 29), `src/Psps.Server/Hosting/ScopedJobRepository.cs` (the scope-per-call pattern to copy), `tests/Psps.Core.Tests/Adapters/FolderLeasesTests.cs`, `tests/Psps.Core.Tests/Adapters/LeasedAdapterFolderLeaseTests.cs` (envelope fact at ~297).
- HTTP: `src/Psps.Adapters.Dropbox/DropboxHttpTiming.cs` and `src/Psps.Adapters.OneDrive/OneDriveHttpTiming.cs` (identical `TimedGate` + `ResponseWaitContent`; `_onSent()` in `finally`), `src/Psps.Adapters.OneDrive/OneDriveClient.cs` (`SendAsync` 172 doc 160–171 stale; `SendRawAsync` 200; `SendWithResponseWaitAsync` 299–314 garbled doc; `Attempt` 316), `src/Psps.Adapters.OneDrive/OneDriveUploadSession.cs` (`Send` 465–476, stale doc about the completing PUT), `src/Psps.Adapters.Dropbox/DropboxClient.cs` (`SendAsync` 191 doc 180–190 stale; `Attempt` 292), `docs/DESIGN_SPEC.md:450` (the "two colons" sentence), `tests/Psps.Adapters.Contract/OneDrive/OneDriveResilienceTests.cs` 255–380 and `Dropbox/DropboxResilienceTests.cs` 280–380 (real 200/300 ms), `OneDriveAttemptTimeoutTests.cs:19`, `DropboxAttemptTimeoutTests.cs:15`, `OneDriveUploadSessionTests.cs` 145, 618, `DropboxUploadSessionTests.cs` 226, 549, 592, `Directory.Packages.props` (no final newline; `TimeProvider.Testing` under `<!-- Misc -->`).
- Metrics: `src/Psps.Core/Adapters/MeteredAdapter.cs` (`OutcomeOf` 30–38, `ListAsync` 46–80; no unit tests exist), `src/Psps.Core/Abstractions/IPspsMetrics.cs`, `src/Psps.Server/Metrics/PrometheusPspsMetrics.cs` (counters 24–26, `WithLabels` 75/80), `src/Psps.Server/Metrics/StateGaugesCollector.cs` (`TimeProvider` 26–30, single flight 36–62, `CollectAsync` 64–80), `src/Psps.Server/Metrics/MetricsEndpoints.cs` (`MetricsAccessHandler` 64–79), `src/Psps.Server/Hosting/ScopePolicies.cs` (`ScopeAuthorizationHandler` 56–70), `src/Psps.Core/Services/PartBufferService.cs` (`InflightBytes` 58, `TryReserveAsync` 63–87, `Release` 89–97), `src/Psps.Core/Services/UploadSessionService.Parts.cs` (`BufferAsync` 231–297: row written at 267–281, `Release` in `finally` 292), `src/Psps.Core/Time/IClock.cs`, `tests/Psps.Server.Tests/Metrics/MetricsEndpointTests.cs` (collector registered with a fake time at ~55), `tests/Psps.Core.Tests/Fakes/RecordingPspsMetrics.cs`, `docs/DESIGN_SPEC.md:947`.
- UploadPartCopy: `src/Psps.Server/Api/S3/Handlers/MultipartHandlers.cs` (`UploadPartCopyAsync` 139–, `NoSuchSourceKey` after it), `src/Psps.Server/Api/S3/Handlers/ObjectHandlers.cs` (CopyObject source 150–166; `MissingAsync` 722–730, `RequireBucketAsync` 735–), `src/Psps.Core/Services/DownloadService.cs` (`OpenAsync(NodeInfo, …)` 79–147: checks the SNAPSHOT's state, re-reads nothing), `src/Psps.Core/Services/UploadSessionService.Parts.cs` (opener overload 31–56 and its doc; resend arm 93–96 reads the whole source), `src/Psps.Server/Api/S3/S3ErrorMapper.cs` 29–33, `tests/Psps.Server.Tests/S3/UploadPartCopyTests.cs` (18 facts; `A_missing_source_is_NoSuchKey` 279), `tests/Psps.Server.Tests/S3/S3ObjectTests.cs` (CopyObject), `docs/FUNCTIONAL_SPEC.md:413`, `docs/s3-api.md:184`.
- Deploy/hardening: `deploy/docker-compose.yml` (trusted-proxy comment 37–43, `TRUSTEDPROXIES__1` 45, MinIO images 95–97 and 116, seed 144–157, network comment 164–170), `deploy/Caddyfile` (HSTS 16 and 48), `deploy/Dockerfile.dockerignore` (names `psps.excalidraw`), `deploy/Dockerfile` (COPYs 13–14; no single-file publish), `deploy/.env.example`, `deploy/README.md` ("Development: the `dev` profile" 255–), `docs/FUNCTIONAL_SPEC.md` 489 and 518–535 (`PSPS_SEED_PARTITIONS`), `docs/SECURITY.md:61`, `tests/Psps.Server.Tests/Logging/SecretsNeverLoggedTests.cs` (fact 250–273; `AssertNotLogged` 275–284 is bound to `_factory`).
- Release/docs: `.github/workflows/release.yml` (`tags: ["v*"]` 12; owner step 69; `${{ matrix.rid }}` 120, 153, 156; bundle 236), `.github/workflows/ci.yml` (`security` job 41–76, `docker` job 77–87), `.github/workflows/live.yml`, `src/Psps.Cli/Psps.Cli.csproj` (comment 7–11, single-file group 12–17), `Directory.Build.props`, `tests/Psps.Server.Tests/VersionTests.cs` (publish result discarded 56–65; `RunAsync` 138–167), `README.md` ("Installing the CLI" 66–96), `src/Psps.Server/OpenApi/OpenApiTransformers.cs` (`TagNameComparer` 27–34, `SortedSet` 58), `tests/Psps.Server.Tests/Docs/OpenApiDocumentTests.cs` (write 93; `Normalize` 126–134), `docs/RELEASE.md`.

## Shared contracts (defined once here; tasks reference them)

```csharp
// Psps.Core.Abstractions.Index — Task 1. One home for the rule both the repository and the fake enforce.
public static class ConfigFieldName { public static bool IsPlainIdentifier(string? field); }   // [A-Za-z0-9_]+, ASCII only

// Psps.Core.Abstractions.Index.IPartitionRepository — Task 1
Task<bool> UpdateConfigFieldAsync(string partitionId, string field, string encryptedValue, DateTimeOffset expectedUpdatedAt, CancellationToken ct);
//   One UPDATE: json_set on config_json WHERE id = @id AND updated_at = @expectedMs (unix ms, the stored form).
//   true = written; false = the row has moved on (a PATCH or reauth committed since the adapter was built);
//   a missing row is still NotFoundException. updated_at is never written.
Task ReplaceConfigAsync(string partitionId, string configJson, DateTimeOffset updatedAt, CancellationToken ct);
//   Reauth only: config_json and updated_at, nothing else. UpdateAsync (PATCH) stops writing config_json at all.

// Psps.Core.Adapters.IPartitionSecretWriter — Task 1 (replaces the M11 signature)
Task PersistSecretAsync(string partitionId, DateTimeOffset builtFromUpdatedAt, string field, string value, CancellationToken ct);
// Psps.Core.Services.PartitionService — Task 1
public Task<bool> PersistSecretAsync(string partitionId, DateTimeOffset expectedUpdatedAt, string field, string value, CancellationToken ct);

// Psps.Core.Abstractions.Storage.PartitionConfig — Task 1. The one write-back lambda (replaces three copies).
public Func<string, CancellationToken, Task>? WriteBackOf(string field);   // null when PersistSecret is null

// Psps.Core.Services — Task 2. Extracted from NamespaceService; constructed by each user from its own dependencies.
internal sealed class CaseGuard(INodeRepository nodes, IBlobRepository blobs, IPartitionRepository partitions, IAdapterRegistry adapters, ILogger log)
{
    // Walks target's segments ONCE for all of the given partitions that are not CaseSensitive; throws ConflictException.
    public Task EnsureNoCaseSiblingAsync(IReadOnlyCollection<Partition> partitions, VirtualPath target, string? excludingNodeId, CancellationToken ct);
    public Task<bool> IsCaseSensitiveAsync(Partition partition, CancellationToken ct);   // build failure → false, logged at Warning
}

// Psps.Core.Adapters — Task 3. Optional; AdapterRegistry passes it to every LeasedAdapter it builds.
public interface IOpenUploads { Task<bool> AnyUnderAsync(string partitionId, ProviderPath folder, CancellationToken ct); }
// Psps.Core.Abstractions.Index.IUploadRepository — Task 3
Task<bool> AnyOpenUnderAsync(string partitionId, string folderProviderPath, CancellationToken ct);
//   uploads WHERE partition_id = @p AND substr(temp_path, 1, length(@prefix)) = @prefix (prefix = folder + "/"); no LIKE, so no wildcard escaping.

// Adapters (both copies of the timing file) — Task 4. CancellationToken last; Arm/Dispose under one lock.
internal sealed class TimedGate : IDisposable { public TimedGate(TimeProvider time, TimeSpan timeout, CancellationToken ct); public static TimedGate Armed(TimeProvider time, TimeSpan timeout, CancellationToken ct); public void Arm(); }

// Psps.Server.Hosting.ScopeRequirement — Task 5. The one scope check both handlers call.
public static bool IsSatisfiedBy(ClaimsPrincipal user, ApiScope minimum);

// Psps.Core.Services.PartBufferService — Task 5
public Task RecordBufferedAsync(long reservedBytes, Func<CancellationToken, Task> record, CancellationToken ct);
//   Runs record (the upload_parts upsert + row update) and releases reservedBytes under the budget gate, so no reader sees both.
public Task<long> CurrentBytesAsync(CancellationToken ct);   // persisted + in-flight, read under the same gate
```

---

## Task 1: refresh-token write-back is a compare-and-swap; PATCH stops writing `config_json`; OAuth factory hygiene

**Files:**
- Create: `src/Psps.Core/Abstractions/Index/ConfigFieldName.cs`, `docs/adr/0030-refresh-token-write-back-compares-updated-at.md`, `tests/Psps.Adapters.Contract/OneDrive/OneDriveFactoryWriteBackTests.cs`, `tests/Psps.Adapters.Contract/Dropbox/DropboxFactoryWriteBackTests.cs`
- Modify: `src/Psps.Core/Abstractions/Index/IPartitionRepository.cs`, `src/Psps.Index/Repositories/PartitionRepository.cs` (`UpdateAsync` marks `ConfigJson` not modified; `UpdateConfigFieldAsync` gains the `updated_at` predicate and a true comment; `ReplaceConfigAsync`), `src/Psps.Core/Adapters/IPartitionSecretWriter.cs`, `src/Psps.Core/Adapters/AdapterRegistry.cs` (pass `partition.UpdatedAt`; keep the `IsRetired` skip as the cheap first check), `src/Psps.Server/Hosting/ScopedPartitionSecretWriter.cs` (a `false` answer is one Warning "superseded"), `src/Psps.Core/Services/PartitionService.cs` (`PersistSecretAsync`), `src/Psps.Core/Services/PartitionService.OAuth.cs` (`CompleteReauthAsync` → `ReplaceConfigAsync`), `src/Psps.Core/Abstractions/Storage/PartitionConfig.cs` (`WriteBackOf`), `src/Psps.Adapters.OneDrive/OneDriveAdapterFactory.cs` + `src/Psps.Adapters.Dropbox/DropboxAdapterFactory.cs` (drop `RotationWriteBack`; Dropbox schema and `ValidateConfig` message from `OAuthClientFields.For(ProviderKind)`), `tests/Psps.Server.Tests/Fakes/RotatingOAuthAdapterFactory.cs` (`WriteBackOf`), `tests/Psps.Core.Tests/Fakes/InMemoryIndex.cs` (new signatures; `ConfigFieldName`), `docs/DESIGN_SPEC.md` §9.1 (line 829: the CAS and the closed window), `docs/adr/0026-…md` (status line only)
- Test: `tests/Psps.Index.Tests/PartitionRepositoryTests.cs`, `tests/Psps.Server.Tests/Partitions/RefreshTokenWriteBackTests.cs`, the two new contract files, `tests/Psps.Core.Tests/Abstractions/ConfigFieldNameTests.cs` (new)

**Interfaces:** Produces `ConfigFieldName`, the new `UpdateConfigFieldAsync`/`ReplaceConfigAsync`/`IPartitionSecretWriter`/`PersistSecretAsync` signatures and `PartitionConfig.WriteBackOf` (shared contracts). Consumes ADR-0026's plumbing.

- [ ] **Step 1: failing repository facts** (`PartitionRepositoryTests`): `UpdateConfigFieldAsync_with_the_current_updated_at_writes_the_field` (true; other fields and `updated_at` unchanged); `UpdateConfigFieldAsync_with_a_stale_updated_at_changes_nothing_and_answers_false`; `UpdateConfigFieldAsync_matches_updated_at_at_millisecond_precision` (an expected value with sub-ms ticks still matches the stored ms); **`UpdateAsync_from_a_stale_read_never_rolls_back_a_written_back_secret`** (read the row, write back `enc:v1:new`, then `UpdateAsync` the stale copy with a new priority: `refreshToken` is still `enc:v1:new`, priority changed); `ReplaceConfigAsync_writes_config_json_and_updated_at_only` (health, quota, used bytes untouched). Adjust the four existing `UpdateConfigFieldAsync_*` facts to the new signature. `ConfigFieldNameTests`: accepts `refreshToken`, `a_1`; refuses `""`, `a.b`, `a b`, `$x`, `é`.
- [ ] **Step 2: implement** the repository, `ConfigFieldName`, the fake, `PartitionService` and `CompleteReauthAsync`. The new comment says what `json_set` buys (no read-modify-write of other fields) and what the predicate buys (no write from an adapter built before the last config commit). It does not claim anything about reauth roll-back.
- [ ] **Step 3: failing server facts** (`RefreshTokenWriteBackTests`): **`A_rotation_after_a_reauth_commit_is_refused_before_the_old_adapter_is_retired`**. Get adapter A, `endpoint.Hold()`, start a call on A, then commit a reauth-shaped config change through `IPartitionRepository.ReplaceConfigAsync` (new token ciphertext, new `updated_at`) WITHOUT asking the registry for the partition, so A is not retired. `Release()`. The call completes. The stored `refreshToken` decrypts to the reauth's value. There is exactly one Warning naming the partition, and no issued token appears anywhere in `Logs.TextSince`. Also `A_patch_racing_a_write_back_keeps_the_written_back_token` (end to end: `PATCH /v1/partitions/{id}` priority after a rotation; stored token is the rotated one). Rewrite the delete-race fact (128–155) to assert on `Logs.TextSince(mark)` (message, exception and every property) for every `endpoint.Issued` value, keeping the single-Warning count.
- [ ] **Step 4: implement** the registry and writer changes. A `false` from the repository is logged once at Warning ("superseded by a configuration change; the stored grant is newer"), partition id and field only.
- [ ] **Step 5: failing factory facts** (contract suite, scripted token endpoint that rotates): `OneDriveFactoryWriteBackTests.A_rotation_on_a_factory_built_adapter_reaches_PersistSecret_as_refreshToken` (build through `OneDriveTestClient.Factory(handler)` with `Partition(driveId, driveType)` plus a recording `PersistSecret`; one `GetQuotaAsync`; exactly one call `("refreshToken", <rotated>)`) and `A_factory_built_adapter_without_PersistSecret_still_rotates_in_memory`. The same two for Dropbox. Also `DropboxConfigTests.The_schema_names_its_client_fields_through_OAuthClientFields`.
- [ ] **Step 6: implement** `WriteBackOf` and use it in both factories and the server fake. Build the Dropbox schema from `OAuthClientFields.For(ProviderKind)`.
- [ ] **Step 7: docs + ADR-0030.** The write-back is keyed on the `updated_at` the adapter was built from. A PATCH or reauth that commits after the build makes the write a no-op. This closes ADR-0026 point 4's window (the database decides, not the retirement race). PATCH no longer writes `config_json`, which closes the roll-back. Reauth writes it through `ReplaceConfigAsync`. Cost if wrong: after a PATCH the old instance's rotation is not stored. The new instance runs on the token stored before it. That is ADR-0026's accepted PATCH exposure, unchanged: Entra keeps an old refresh token valid, and Dropbox and Drive do not rotate. If a strict-rotation provider appears, key the CAS on the token ciphertext instead. ADR-0026's status gains "Amended by ADR-0030 (M12)". Gate; commit `M12.1: refresh-token write-back compares updated_at; PATCH no longer writes config_json; one write-back helper`.

---

## Task 2: case guard follow-ups: one walk, restore and migration guarded, transient `423`, Drive and NFC fixes

**Files:**
- Create: `src/Psps.Core/Services/CaseGuard.cs`, `docs/adr/0031-case-guard-covers-restore-and-migration.md`
- Modify: `src/Psps.Core/Services/NamespaceService.cs` (use `CaseGuard`; correct the copy comment at 288–289), `src/Psps.Core/Services/TrashService.cs` (`RestoreAsync`: guard the destination on the blob's partition, before the overwrite trash), `src/Psps.Core/Services/BlobMigrator.cs` (guard a LIVE holder's path on the target partition, excluding the holder, before the reservation), `src/Psps.Core/Jobs/Handlers/DrainJob.cs` + `RebalanceJob.cs` (`ConflictException` is skippable, with the docs saying why), `src/Psps.Server/Hosting/PspsExceptionHandler.cs:109` (`retryable: e.ProviderStatus == 423`), `src/Psps.Adapters.GoogleDrive/FolderIdCache.cs` (`FindChildAsync`: oldest EXACT spelling, else oldest of all), `src/Psps.Adapters.OneDrive/OneDriveAdapter.cs` + `src/Psps.Adapters.Dropbox/DropboxAdapter.cs` (one loop shape and one `EnsureExactSpellingAsync` body; both take the level's requested path from `ProviderPath.Prefix(n)`), `src/Psps.Core/Paths/ProviderPath.cs` (`Prefix(int segmentCount)`), `src/Psps.Core/Paths/Nfc.cs` (doc), `docs/FUNCTIONAL_SPEC.md` §15 (line 435: restore and migration; `retryable` true for a provider lock), `docs/DESIGN_SPEC.md` §5.4 (line 289), `docs/adr/0025-…md` (status line only)
- Test: `tests/Psps.Core.Tests/Services/CaseGuardTests.cs`, `tests/Psps.Core.Tests/Jobs/DrainJobTests.cs`, `RebalanceJobTests.cs`, `tests/Psps.Core.Tests/Paths/NfcTests.cs`, `ProviderPathTests.cs`, `tests/Psps.Adapters.Contract/GoogleDrive/GoogleDriveOperationsTests.cs`, `tests/Psps.Server.Tests/Api/CaseCollisionTests.cs`

**Interfaces:** Produces `CaseGuard` and `ProviderPath.Prefix`. Consumes ADR-0025's guard semantics unchanged for move/copy/folder move.

- [ ] **Step 1: failing Core facts** (`CaseGuardTests`, `ServiceTestHarness`): `A_restore_to_a_path_beside_a_case_sibling_is_a_conflict_and_moves_nothing` (restore with `toPath` `/x/report.txt` beside live `/x/Report.txt` on the blob's partition; `ConflictException`, the trash entry is still trashed, zero provider calls); `A_restore_with_overwrite_onto_a_case_sibling_trashes_nothing`; `A_folder_move_over_three_partitions_lists_each_target_level_once` (a counting `INodeRepository` decorator: `ListChildrenAsync` calls = target depth, not depth × 3); `An_adapter_that_cannot_be_built_counts_as_case_insensitive_and_logs_a_warning` (`CapturingLogger`, one Warning naming the partition); `A_reference_copy_beside_a_case_sibling_is_refused_because_promotion_would_move_it_there` (dedup on, so the copy is a reference; still `ConflictException`. This pins the corrected rationale.); `A_dedup_reference_counts_as_occupying_its_own_path` (a sibling that is a reference whose holder lives elsewhere still conflicts: the documented choice for carry 9).
- [ ] **Step 2: failing job facts:** **`DrainJobTests.A_blob_whose_target_holds_a_case_sibling_is_skipped_and_copies_nothing`** (the target partition holds `/x/Report.txt`, the drained blob is `/x/report.txt`; the job completes, `skipped` = 1, its reason names the blob, the target adapter records zero `PutAsync`, and the other blobs moved); `RebalanceJobTests.A_move_onto_a_case_sibling_is_skipped`; `BlobMigratorTests.A_trashed_holder_is_not_case_guarded` (trash slots are unique names).
- [ ] **Step 3: implement** `CaseGuard`. It filters to case-insensitive partitions first and returns at once if none is left. It walks the target's segments once, and computes each case-variant child's partition set once (the blob's partition for a file, `ListPartitionIdsUnderAsync` for a folder), intersected with the filtered set. Wire it into the three services. Add `ConflictException` to both `IsSkippable` lists. Rescan gets no guard: whatever it imports already coexists on the provider, so it cannot create a collision there. ADR-0031 says so. Correct the copy comment: a reference copy writes nothing now, but `BlobService.PromoteAsync` moves the object onto the reference's path when the canonical holder goes, so its path must be placeable on that partition. Document carry 9 in the `CaseGuard` doc: the guard compares node names, and a reference node counts as occupying its path. Both choices err toward a refusal, never toward a silent merge.
- [ ] **Step 4: failing adapter and path facts:** `GoogleDriveOperationsTests.StatAsync_prefers_the_exact_spelling_over_an_older_case_variant` (scripted `files.list` answers `report.txt` (older) and `Report.txt`; stat `Report.txt` reports `Report.txt`) and `StatAsync_falls_back_to_the_oldest_match_when_none_is_exact`; `ProviderPathTests.Prefix_takes_the_first_n_segments` (0 is root, n = length is the path, out of range throws); `NfcTests` rewritten with escapes: `"Café.txt"` is first asserted NOT `IsNormalized(FormC)`, then `Nfc.Of` gives `"Café.txt"`; plus `Parse_normalises_but_the_record_constructor_does_not`.
- [ ] **Step 5: implement.** Fix `Nfc.Of`'s doc. `ProviderPath.Parse` and `VirtualPath.Parse` normalise; `new ProviderPath(…)` does not. A name that cannot be normalised is returned as given, which `Parse` would refuse. Unify the two `EnsureFolderAsync` loops on OneDrive's `foreach` shape with `folder.Prefix(index - firstFolderLevel + 1)`. Existing `EnsureFolderAsync` facts must stay green unchanged.
- [ ] **Step 6: failing HTTP facts** (`CaseCollisionTests`): `A_provider_lock_answers_409_with_retryable_true` (a stub throwing `StorageConflictException(…, providerStatus: 423)`); `A_provider_name_conflict_still_answers_retryable_false` (409). Implement.
- [ ] **Step 7: docs + ADR-0031** (restore and migration are guarded; a migration conflict is a per-blob skip; `423` is retryable; the reference-copy rationale corrected; rescan needs no guard; cost if wrong: a drain leaves case-colliding blobs behind for the operator, named in its result). ADR-0025's status gains "Amended by ADR-0031 (M12)". Gate; commit `M12.2: case guard walks once, guards restore and migration, a provider lock is retryable; Drive exact-spelling stat`.

---

## Task 3: folder lease: close the between-request gap; cancelled-token and envelope facts

**Files:**
- Create: `src/Psps.Core/Adapters/IOpenUploads.cs`, `src/Psps.Server/Hosting/ScopedOpenUploads.cs`, `docs/adr/0032-folder-lease-consults-open-uploads.md`
- Modify: `src/Psps.Core/Adapters/FolderLeases.cs` (`ct.ThrowIfCancellationRequested()` before any grant, both paths), `src/Psps.Core/Adapters/LeasedAdapter.cs` (optional `IOpenUploads` + partition id; `DeleteFolderIfEmptyAsync` asks it AFTER the exclusive lease is held and BEFORE the inner call; "yes" returns like "not empty", logged at Debug), `src/Psps.Core/Adapters/AdapterRegistry.cs` (optional `IOpenUploads` ctor parameter, passed to each `LeasedAdapter`), `src/Psps.Core/Abstractions/Index/IUploadRepository.cs` + `src/Psps.Index/Repositories/UploadRepository.cs` (`AnyOpenUnderAsync`), `tests/Psps.Core.Tests/Fakes/InMemoryIndex*.cs`, `src/Psps.Server/PspsServer.cs` (register `ScopedOpenUploads`), `docs/DESIGN_SPEC.md` §5.2 (line 272: replace the residual sentence), `docs/adr/0024-…md` (status line only)
- Test: `tests/Psps.Core.Tests/Adapters/FolderLeasesTests.cs`, `LeasedAdapterFolderLeaseTests.cs`, `tests/Psps.Index.Tests/UploadRepositoryTests.cs`, `tests/Psps.Server.Tests/FolderGapTests.cs` (new)

**Interfaces:** Produces `IOpenUploads`, `IUploadRepository.AnyOpenUnderAsync`. Consumes ADR-0024's lease.

- [ ] **Step 1: failing lease facts:** `FolderLeasesTests.A_shared_request_with_a_cancelled_token_acquires_nothing` (throws `OperationCanceledException`; `Count` is 0; a following exclusive acquires at once) and `An_exclusive_request_with_a_cancelled_token_acquires_nothing`; `LeasedAdapterFolderLeaseTests.An_envelope_around_a_JSON_adapter_state_round_trips_verbatim` (adapter state `{"v":1,"uri":"https://x/y?a=\"b\""}` wraps and unwraps byte for byte) and `A_JSON_adapter_state_that_is_not_the_envelope_is_passed_through` (an adapter's own two-property object with other names is never mistaken for the envelope).
- [ ] **Step 2: implement** the two `ThrowIfCancellationRequested` calls.
- [ ] **Step 3: failing gap facts:** **`LeasedAdapterFolderLeaseTests.A_delete_between_two_requests_of_an_open_upload_leaves_the_folder`** (a fake `IOpenUploads` answering yes for `a`; `DeleteFolderIfEmptyAsync("a")` never reaches the inner adapter); `A_delete_with_no_open_upload_under_it_proceeds`; `An_adapter_with_AtomicEmptyFolderDelete_never_asks`; `UploadRepositoryTests.AnyOpenUnderAsync_matches_only_temp_paths_under_the_folder` (`a/x` is not under `a/x2`; `%` and `_` in names are literal; other partitions do not count). Server level, `FolderGapTests.A_REST_resumable_upload_survives_its_folder_emptying_between_parts` (LocalFs: begin a session into `/vol/new/f.bin`, put part 1, trash the only other file in `/vol/new` (its cleanup offers the folder), put part 2 and complete; the object is there).
- [ ] **Step 4: implement.** Check that the `uploads` row is written before the session that `BeginUploadAsync` returned is disposed (`UploadSessionService`). If it is not, move the insert first. A begin then holds the shared lease until its row exists, and a later exclusive sees the row.
- [ ] **Step 5: docs + ADR-0032** (the lease now covers an upload, not a session object; the probe runs under the exclusive lease, so a begin cannot slip between check and delete; cost if wrong: one indexed query per empty-folder delete, and a folder whose upload was abandoned stays until the cleanup job expires the row and the next delete offer). ADR-0024's status gains "Amended by ADR-0032 (M12)". Gate; commit `M12.3: the empty-folder delete consults open uploads; cancelled tokens acquire no lease`.

---

## Task 4: OneDrive and Dropbox HTTP: a race-free `TimedGate`, fake-time facts, stale comments

**Files:**
- Modify: `src/Psps.Adapters.OneDrive/OneDriveHttpTiming.cs` + `src/Psps.Adapters.Dropbox/DropboxHttpTiming.cs` (identical edits: `CancellationToken` last; `Arm`/`Dispose` under one `Lock` with a `_disposed` flag, `Arm` after dispose a no-op; `ResponseWaitContent` calls `_onSent` only after `CopyToAsync` COMPLETES, not in `finally`), every `TimedGate`/`Armed` call site (`OneDriveClient.cs`, `OneDriveAdapter.cs` 565/613/739/781, `DropboxClient.cs`, `DropboxAdapter.cs` 151/240/422, `DropboxUploadSession*.cs`), `src/Psps.Adapters.OneDrive/OneDriveUploadSession.cs` (`Send(request, carriesCallerBody, ct)`; true doc), `OneDriveClient.cs` (`SendAsync` and `SendWithResponseWaitAsync` docs), `DropboxClient.cs` (`SendAsync` doc), `OneDriveAdapterFactory.cs` (probe uses `OneDriveResilienceOptions.Default.EffectiveMaxErrorBodyBytes` and the same `Default` instance as its pipeline), `docs/DESIGN_SPEC.md:450` ("minus the occupant-id reconciliation; Graph's `conflictBehavior` of `fail` alone…"), `Directory.Packages.props` (final newline; `TimeProvider.Testing` moves under `<!-- Tests -->`)
- Test: `tests/Psps.Adapters.Contract/OneDrive/OneDriveResilienceTests.cs`, `Dropbox/DropboxResilienceTests.cs`, `OneDriveAttemptTimeoutTests.cs`, `DropboxAttemptTimeoutTests.cs`, `OneDriveUploadSessionTests.cs`, `DropboxUploadSessionTests.cs`, `tests/Psps.Adapters.Contract/Http/TimedGateTests.cs` (new; one class per adapter copy; both adapter csprojs already grant `InternalsVisibleTo` to `Psps.Adapters.Contract`)

**Interfaces:** `TimedGate` per the shared contract. No public API change.

- [ ] **Step 1: failing gate facts** (`TimedGateTests`, `FakeTimeProvider`): `Arm_after_Dispose_creates_no_timer_and_does_not_throw`; `Concurrent_Arm_and_Dispose_never_throw` (1 000 iterations, `Parallel.Invoke`); `Arm_twice_starts_one_timer`; `A_failed_serialisation_never_arms_the_response_wait_timer` (the inner content throws mid-copy; the gate's token stays uncancelled after advancing past the timeout, and the send surfaces the inner exception, not a timeout).
- [ ] **Step 2: implement**, both copies, and every call site to the new parameter order.
- [ ] **Step 3: convert the real-delay facts to fake time.** Every fact listed under "Existing code" (HTTP) that sets a 300 ms timeout or `Task.Delay(200)` moves to `FakeTimeProvider` + `Advance`, so it no longer depends on the wall clock: the attempt-timeout classes, the four response-wait facts per adapter, and the upload-session attempt facts. `Timeout = 20_000` stays as a hang guard only. Each converted fact must still fail when the production timer is removed: check this once per fact by commenting out the `Arm` call locally.
- [ ] **Step 4: failing coverage facts:** slow body, not cut off: `A_simple_put_whose_body_is_slow_to_send_is_not_cut_off` and `A_session_completion_whose_tail_is_slow_to_send_is_not_cut_off` (OneDrive); `A_simple_upload_whose_body_is_slow_to_send_is_not_cut_off` and `A_finish_whose_body_is_slow_to_send_is_not_cut_off` (Dropbox). Bounded bodies end to end: `An_upload_session_fragment_error_with_a_10_MiB_body_reads_at_most_the_cap` (OneDrive) and `An_append_error_with_a_10_MiB_body_reads_at_most_the_cap` (Dropbox). Both assert on the bytes the scripted stream handed out and that the code still maps when the JSON fits. Plus `The_drive_probe_reads_at_most_the_configured_error_cap`.
- [ ] **Step 5: implement** whatever fails; fix the stale comments and the DS sentence; the props nits. Gate; commit `M12.4: race-free TimedGate armed only on a sent body, fake-time facts, end-to-end bounded-body facts`.

---

## Task 5: metrics corrections

**Files:**
- Create: `tests/Psps.Core.Tests/Adapters/MeteredAdapterTests.cs`, `tests/Psps.Server.Tests/Metrics/StateGaugesCollectorTests.cs`, `docs/adr/0033-metrics-outcome-and-series-lifetime.md`
- Modify: `src/Psps.Core/Adapters/MeteredAdapter.cs` (`MeterAsync(call, ct)`; `OutcomeOf(error, callerCancelled)`: an `OperationCanceledException` is uncounted only when the caller's token is cancelled, otherwise `unavailable`), `src/Psps.Server/Hosting/ScopePolicies.cs` (`ScopeRequirement.IsSatisfiedBy`), `src/Psps.Server/Metrics/MetricsEndpoints.cs` (`MetricsAccessHandler` calls it), `src/Psps.Server/Metrics/StateGaugesCollector.cs` (`IClock`; on refresh, removes `psps_transfer_bytes_total` and `psps_provider_requests_total` label sets whose `partition` is no longer a partition name, through prometheus-net `GetAllLabelValues()` + `RemoveLabelled`; reads `partBuffer.CurrentBytesAsync`), `src/Psps.Server/Metrics/PrometheusPspsMetrics.cs` (expose what the collector needs), `src/Psps.Core/Services/PartBufferService.cs` (`RecordBufferedAsync`, `CurrentBytesAsync`), `src/Psps.Core/Services/UploadSessionService.Parts.cs` (`BufferAsync` records through `RecordBufferedAsync`; the failure path still `Release`s), `tests/Psps.Server.Tests/Metrics/MetricsEndpointTests.cs` (the collector now takes the fake `IClock`), `docs/DESIGN_SPEC.md` §13 (line 947 and the gauges paragraph)
- Test: `MeteredAdapterTests`, `StateGaugesCollectorTests`, `MetricsEndpointTests`, `tests/Psps.Core.Tests/Services/PartBufferServiceTests.cs`, `tests/Psps.Server.Tests/Hosting/ScopePoliciesTests.cs` (new)

**Interfaces:** `ScopeRequirement.IsSatisfiedBy`, `PartBufferService.RecordBufferedAsync`/`CurrentBytesAsync` (shared contracts). Metric names and labels unchanged.

- [ ] **Step 1: failing Core facts** (`MeteredAdapterTests`, `RecordingPspsMetrics`): `A_cancellation_the_caller_asked_for_is_not_counted`; `A_cancellation_the_caller_did_not_ask_for_counts_as_unavailable` (the inner adapter throws `TaskCanceledException` while the caller's token is live); `A_listing_abandoned_by_its_consumer_counts_ok_once` (consumer throws after the first item: one `ok`; the documented ruling for carry 31); `A_listing_that_fails_mid_enumeration_counts_its_failure`; `Not_found_counts_ok`. `PartBufferServiceTests.A_recorded_part_is_never_counted_twice` (a `record` delegate that blocks; `CurrentBytesAsync` started meanwhile returns only after it, and equals persisted + in-flight without the part counted twice).
- [ ] **Step 2: implement** the Core half.
- [ ] **Step 3: failing server facts:** `MetricsEndpointTests.A_HEAD_request_counts_no_out_bytes` (REST `HEAD /v1/files/content?path=…` and S3 `HeadObject`: `direction="out"` unchanged); `A_removed_partition_leaves_no_counter_series` and `A_renamed_partition_leaves_no_series_under_its_old_name` (after traffic, `DELETE`/`PATCH name`, advance the fake clock past `CacheFor`, scrape: the old name appears in no line). `StateGaugesCollectorTests.Concurrent_scrapes_share_one_refresh` (a counting `IPartitionRepository`: 10 parallel `RefreshAsync` → 1 `GetAllAsync`) and `A_refresh_inside_the_cache_window_runs_no_query`. `ScopePoliciesTests.IsSatisfiedBy_orders_ro_rw_admin` and `Metrics_access_uses_the_same_check` (an `rw` key passes `/metrics`; a key with a garbage scope claim is `401`).
- [ ] **Step 4: implement** the server half.
- [ ] **Step 5: docs + ADR-0033** (DS §13 said every OCE goes uncounted; now only a caller cancel does. A listing abandoned by its consumer counts `ok`, because the provider answered every page it was asked for. A series for a partition that no longer exists is removed at the next gauge refresh, at most `CacheFor` after the change. Cost if wrong: a counter reset is visible in `rate()` for a renamed partition, which Prometheus already treats as a reset.) Gate; commit `M12.5: metrics: timeouts count as unavailable, stale partition series removed, one scope check, no part counted twice`.

---

## Task 6: `UploadPartCopy`: re-read the source before opening it; `NoSuchBucket`; missing facts

**Files:**
- Create: `docs/adr/0034-copy-source-is-re-read-before-it-is-opened.md`
- Modify: `src/Psps.Core/Services/DownloadService.cs` (`OpenAsync(NodeInfo, …)`: re-read the node by id and its blob; the node must still be live and still reference the snapshot's blob, else `NotFoundException`; open with the RE-READ blob's `ProviderRef` and partition; doc says exactly that), `src/Psps.Server/Api/S3/Handlers/MultipartHandlers.cs` (inside the opener, `NotFoundException`/`BlobNotFoundException`/`StorageNotFoundException` → `NoSuchSourceKey(from)`; a missing source BUCKET → `404 NoSuchBucket` naming the source bucket, checked only on the failure path like `MissingAsync`), `src/Psps.Server/Api/S3/Handlers/ObjectHandlers.cs` (CopyObject: the same `NoSuchBucket` rule), `src/Psps.Core/Services/UploadSessionService.Parts.cs` (opener-overload doc: the source is opened once the part is validated, so a resend (an identical part already received) still reads it in full for the MD5 compare, and a part refused for want of buffer budget has already opened it), `docs/FUNCTIONAL_SPEC.md` §14.2 (line 413) and §14.3, `docs/s3-api.md` (184 and the error table)
- Test: `tests/Psps.Server.Tests/S3/UploadPartCopyTests.cs`, `tests/Psps.Server.Tests/S3/S3ObjectTests.cs`, `tests/Psps.Core.Tests/Services/DownloadServiceTests.cs`, `tests/Psps.Server.Tests/Api/ShareEndpointsTests.cs` + `SharePublicEndpointTests.cs` (the share route keeps passing)

**Interfaces:** No signature change; `OpenAsync(NodeInfo, …)` becomes stricter for every caller (S3 copy, shares).

- [ ] **Step 1: failing facts:** **`UploadPartCopyTests.A_source_purged_while_the_part_waits_is_NoSuchKey_and_reads_nothing`** (hold the upload's lock with an in-flight part whose body is gated; meanwhile send the `UploadPartCopy`, then `DELETE` the source and purge it from trash; release. The answer is `404 NoSuchKey` with `<Resource>` naming the SOURCE key. The fault-injected source adapter records zero `OpenReadAsync`. `next_part` is unchanged.) `A_source_trashed_while_the_part_waits_is_NoSuchKey`. `A_zero_byte_source_as_the_last_part_completes` (the part ETag is the empty MD5; the completed object is empty and its composite ETag matches an equivalent `UploadPart`). `A_copy_that_fails_mid_read_leaves_the_part_unrecorded_and_a_retry_succeeds` (the source stream throws after N bytes; `ListParts` shows no part; the retry completes and the object's SHA-256 matches the source range). `A_missing_source_bucket_is_NoSuchBucket`. `S3ObjectTests.CopyObject_from_a_missing_source_bucket_is_NoSuchBucket`. `DownloadServiceTests.Opening_a_stale_snapshot_of_a_trashed_node_is_NotFound` and `Opening_a_snapshot_whose_node_now_holds_a_different_blob_is_NotFound`.
- [ ] **Step 2: implement.** Update `A_missing_source_is_NoSuchKey` only if its resource assertion changes.
- [ ] **Step 3: conformance.** `PSPS_REQUIRE_DOCKER=1 dotnet test tests/Psps.S3Conformance -- --filter-trait Category=Conformance` stays 6/6 (`AwsCliTests.Aws_cli_builds_objects_from_upload_part_copy` included).
- [ ] **Step 4: docs + ADR-0034** (re-read before opening, so the snapshot's checks are real; `NoSuchBucket` for a missing source bucket on both copy operations, as AWS answers; cost if wrong: two index reads per copied part and per share download). Gate; commit `M12.6: copy sources are re-read before they are opened; a missing source bucket is NoSuchBucket; zero-byte and retry facts`.

---

## Task 7: deploy and hardening

**Files:**
- Modify: `deploy/Dockerfile.dockerignore` (an allowlist: `*`, then `!global.json`, `!Directory.Build.props`, `!Directory.Build.targets`, `!Directory.Packages.props`, `!psps.sln`, `!src/`, then `**/bin/` and `**/obj/` re-excluded; the header comment says why: anything not built from never enters the context, untracked files included, without naming them), `deploy/docker-compose.yml` (MinIO and `mc` images pinned `tag@sha256:<digest>`; trusted-proxy comment rewritten: `TRUSTEDPROXIES__1` is inert while the server listens on `0.0.0.0`, and is kept for a `[::]` listener; re-read every IPv6 comment against the as-built network and fix the stale one; seed comment: the MinIO credentials are spliced into JSON as text, so they must not contain `"` or `\`), `deploy/Caddyfile` (`@hsts not host localhost 127.0.0.1 ::1` + `header @hsts Strict-Transport-Security …`, in both the live and the commented wildcard block), `deploy/.env.example` (the same credential-character note beside `PSPS_DEV_MINIO_*` if present, else in the README), `deploy/README.md` (dev section names `pgsty/minio` and `pgsty/mc`, the digests, the override variables, why they are not `minio/*`, and that dev credentials are throwaway), `docs/FUNCTIONAL_SPEC.md` §18 (518–535: seeds are for dev or throwaway credentials; the environment is readable through `docker inspect`; production adds partitions through the API), `docs/DESIGN_SPEC.md` §12 (HSTS not sent on loopback names), `docs/SECURITY.md` (Semgrep parses C# primary constructors only partly, so a rule can miss a parameter captured that way; review covers it), `tests/Psps.Server.Tests/Logging/SecretsNeverLoggedTests.cs` (`AssertNotLogged(PspsFactory, mark, …)`, used by the S3 health-check fact too)
- Test: `SecretsNeverLoggedTests.An_s3_add_refused_by_the_health_check_logs_no_secret` (now asserts the logs are non-empty first)

**Interfaces:** none.

- [ ] **Step 1: the fact.** Refactor `AssertNotLogged` to take the factory and use it in the S3 health-check fact. Confirm it would fail on an empty capture: comment out the server's warning locally, see red, restore.
- [ ] **Step 2: dockerignore allowlist.** Verify with `docker build -f deploy/Dockerfile -t psps:m12 .` (succeeds), then `docker run --rm psps:m12 --version`. Then check the context holds no stray file: build a throwaway `FROM busybox` + `COPY . /ctx` + `RUN find /ctx -maxdepth 1` with `-f` pointing at a temp Dockerfile that has the same `.dockerignore` beside it. That `find` runs inside the container on `/ctx` only. Record the listing.
- [ ] **Step 3: Compose and Caddy.** Resolve digests with `docker buildx imagetools inspect pgsty/minio:RELEASE.2026-08-04T00-00-00Z` (and `pgsty/mc:…`). If the network is unavailable, keep the tags and record the gap. Validate: `docker compose -f deploy/docker-compose.yml --profile dev config -q`, `--profile prod config -q`, and `docker run --rm -v "$PWD/deploy/Caddyfile:/etc/caddy/Caddyfile:ro" -e PSPS_PUBLIC_HOST=localhost caddy:2 caddy validate --config /etc/caddy/Caddyfile`. Then replay the dev smoke: `up -d --build --wait`, `curl -skI https://localhost:<port>/healthz` has NO `Strict-Transport-Security`, the seeded partitions are listed, `down -v`. With `PSPS_PUBLIC_HOST=psps.example.test` the `caddy adapt` output still carries the HSTS header for that host (the `adapt` JSON is enough: no certificate is needed).
- [ ] **Step 4: docs** (FS §18, DS §12, SECURITY.md, deploy README). Gate; commit `M12.7: dockerignore allowlist, digest-pinned dev images, no HSTS on loopback, seed and proxy comments, Semgrep note`.

---

## Task 8: release pipeline and the published OpenAPI document

**Files:**
- Modify: `.github/workflows/release.yml` (`tags: ['v[0-9]+.[0-9]+.[0-9]+', 'v[0-9]+.[0-9]+.[0-9]+-*']`, and the `version` job refuses a `VERSION` that is not SemVer 2.0 by regex before any side effect; a `security` job that calls the reusable one and gates `version`; `image` builds `linux/amd64` with `load: true` first, smoke-runs `--version` (equals `$VERSION`) and `/healthz` (a container with `PSPS_SERVER__ALLOWINSECURE=true`, polled until `200` or 60 s), and only then builds and pushes both platforms from the warm cache; owner and `matrix.rid` go through `env:`; bundle `tar -C deploy-bundle -czf … psps-deploy-$VERSION` with the files under that folder), `.github/workflows/ci.yml` (`security` gains `on: workflow_call` via a new `.github/workflows/security.yml` that both callers use; `ci.yml` keeps `dependency-review` on `pull_request` in its own job), `.github/workflows/live.yml` (SHA pins), every `uses:` in the four workflows pinned `owner/action@<40-hex sha> # vN.M.P` (resolve with `git ls-remote https://github.com/<owner>/<action> refs/tags/<tag>`, taking the peeled `^{}` commit of an annotated tag), `src/Psps.Cli/Psps.Cli.csproj` (comment: the image is a framework-dependent publish, not single-file), `Directory.Build.props` (`<DebugType>embedded</DebugType>` when `'$(PublishSingleFile)'=='true'`, so it applies to every referenced project, since a `-p:` global property reaches them all; drop the line from the csproj), `tests/Psps.Server.Tests/VersionTests.cs` (assert the publish exit code with its stdout/stderr; a second `Release` fact), `README.md` (Linux needs ICU: `libicu` (Debian/Ubuntu `apt install libicu-dev`, or the distro's `libicu7x`), with ADR-0015 as the reason; the download commands take the latest tag from the `releases/latest` redirect: `VERSION=$(curl -sI https://github.com/lockerbill/ps-ps/releases/latest | sed -n 's#^location: .*/tag/v\([^[:space:]]*\).*#\1#Ip')`, plus a PowerShell equivalent), `docs/RELEASE.md` (tag pattern, the security job, the image smoke), `src/Psps.Server/OpenApi/OpenApiTransformers.cs` (two DISTINCT tags with one name throw `InvalidOperationException` naming it; the comparer stays name-ordinal), `tests/Psps.Server.Tests/Docs/OpenApiDocumentTests.cs` (`JsonWriterOptions { Indented = indented, NewLine = "\n" }`)
- Create: `.github/workflows/security.yml`, `tests/Psps.Server.Tests/Docs/PspsOpenApiDocumentTransformerTests.cs`

**Interfaces:** Release artefacts unchanged except the deploy tarball's top-level folder `psps-deploy-<version>/`.

- [ ] **Step 1: failing facts:** `VersionTests.The_informational_version_is_overridable_at_build_time` now asserts the publish exit code is 0 (break it locally with a bad `-p:` to see the new assertion message, then restore); `VersionTests.A_single_file_publish_embeds_every_pdb` (`Category=Release`: publish for the current RID with `-p:PublishSingleFile=true`; the output directory holds the executable and no `*.pdb`); `PspsOpenApiDocumentTransformerTests.Two_distinct_tags_with_one_name_fail_loudly`, `Tags_come_out_sorted_by_name`; `OpenApiDocumentTests.The_regenerated_document_uses_LF_only` (normalise with `indented: true`; no `\r`).
- [ ] **Step 2: implement** the props, test, transformer and `Normalize` changes. Run `dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Release` (2/2). Regenerate with `PSPS_UPDATE_OPENAPI=1` on this Windows machine; `git diff --stat docs/openapi/v1.json` is empty and `git ls-files --eol docs/openapi/v1.json` shows `w/lf`.
- [ ] **Step 3: workflows.** Make the edits, then run `actionlint` on all four files, clean. Replay what can run locally: the bundle step in Git Bash (`tar tzf` lists `psps-deploy-<v>/docker-compose.yml` …); the version regex against `1.2.3`, `1.2.3-rc.1` (accepted) and `1.2`, `v1.2.3`, `1.2.3.4`, `latest` (refused); the image smoke against a local `docker build` of `deploy/Dockerfile`. Record the resolved SHAs and their tags in the task report. If the network is unavailable, keep the tags and record the gap.
- [ ] **Step 4: docs** (README, RELEASE.md). Gate; commit `M12.8: release on SemVer tags only, security gate and image smoke, SHA-pinned actions, embedded pdbs, LF OpenAPI regenerate`.

---

## Task 9: acceptance, M12 record

**Files:**
- Modify: `docs/IMPLEMENTATION_PLAN.md`: an `## M12 — Post-v1 carries` section after M11 (steps = Tasks 1–8, acceptance = "every in-scope carry closed with a fact or a recorded ruling; gate, Conformance, Perf and Release green"); its record in the M11 record's style (evidence per task with commits, the carry list ticked 1–57 against tasks, rulings of note, ADR-0030–0034, the out-of-scope list, the carried-forward gap); the dependency graph gains `→ M12`; the "Carries after M11" heading gains "(closed in M12 except the items listed there as out of scope)". Also this plan's Acceptance table, and a `docs/RELEASE.md` log row for this run.

- [ ] **Step 1: full gate** with counts, then `dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Perf` (3/3, peak memory under DS §14's 300 MiB), `-- --filter-trait Category=Release` (2/2), and `PSPS_REQUIRE_DOCKER=1 dotnet test tests/Psps.S3Conformance -- --filter-trait Category=Conformance` (6/6). Run `dotnet list package --vulnerable --include-transitive`, the ci.yml Semgrep command in Docker, and `actionlint`. Record each.
- [ ] **Step 2: tick the carries.** Every one of 1–57 gets a task and commit, or a ruling with its file:line. The out-of-scope items are restated with one-line reasons.
- [ ] **Step 3: close.** Fill the Acceptance table and write the record. Gate; commit `M12.9: acceptance, M12 record`.

---

## Acceptance (filled by Task 9)

| Criterion | Evidence |
|---|---|
| Write-back CAS, PATCH roll-back closed, factory wiring tested (carries 1–7) | Met. Task 1 `6463860`, ADR-0030. `RefreshTokenWriteBackTests.A_rotation_after_a_reauth_commit_is_refused_before_the_old_adapter_is_retired`, `PartitionRepositoryTests.UpdateAsync_from_a_stale_read_never_rolls_back_a_written_back_secret`, `OneDriveFactoryWriteBackTests`, `DropboxFactoryWriteBackTests`. |
| Case guard follow-ups (carries 8–16) | Met. Task 2 `1ce0abb`/`1128c7e`, ADR-0031. Carry 9 closed by ruling (`CaseGuard.cs:19–26`); rescan unguarded by ruling (ADR-0031 point 7). Review Focus 4 met by ruling, not as written: a drain skips the colliding blob, then ends failed naming it (ADR-0031 decision 4). |
| Folder lease gap closed, lease facts (carries 17–19) | Met. Task 3 `725d43f`/`f47fec3`, ADR-0032. `LeasedAdapterFolderLeaseTests.A_delete_between_two_requests_of_an_open_upload_leaves_the_folder`, `FolderGapTests`; SQLite prefix matches count characters. |
| OneDrive/Dropbox HTTP (carries 20–26) | Met. Task 4 `295283d`, no ADR. `TimedGateTests` (both copies), fake-time facts, slow-body and 10 MiB bounded-body facts. |
| Metrics (carries 27–33) | Met. Task 5 `5730ad7`, ADR-0033; collector removal order and `HasAdminScope` in M12.10 `1d0ba1b`. Carry 31 closed by ruling (`MeteredAdapter.cs:17`). |
| `UploadPartCopy` (carries 34–37); Conformance 6/6 | Met. Task 6 `ee48637`/`ae2d0e0`, ADR-0034. `UploadPartCopyTests.A_source_purged_while_the_part_waits_is_NoSuchKey_and_reads_nothing`. Conformance 6/6 at `e312bf4`. Added tasks: 6b `de7df36`/`e8c15de` (blob lock), 6c `8e2e4e8` (ADR-0035), 6d `f7decb6` (move under the blob lock), 6e `e312bf4` (ADR-0036). |
| Deploy and hardening (carries 38–46) | Met. Task 7 `a20f189`, no ADR. Allowlist `.dockerignore`, digest-pinned dev images, no HSTS on loopback, FS §18 and `SECURITY.md` notes, empty-log guard. |
| Release and OpenAPI (carries 47–57); `actionlint` clean; no workflow run claimed | Met. Task 8 `9796d6f`, no ADR. `actionlint` 1.7.12: 0 errors in 4 files. No workflow has run on GitHub (no remote). |
| Out of scope restated (Box, folder shares, `compose-smoke` IPv6 on GitHub, live-only questions) | Met. Restated with reasons in the M12 record in `docs/IMPLEMENTATION_PLAN.md`. |
| Gate, Perf, Release, Conformance, vulnerable packages, Semgrep | Met at `e312bf4`: build 0 warnings; gate 3852 total / 3688 passed / 0 failed / 164 skipped; Perf 4/4 (1 GiB transfer peak 158.8 MiB, growth 88.8 MiB, under 300 MiB); Release 2/2; Conformance 6/6; Semgrep 0 findings in 941 files. Vulnerable packages: none in 16 projects (at `f7decb6`; 6e changed no package). The first run, at `f7decb6`, failed Perf twice; Task 6e fixed the cause. |

## Rulings made while writing this plan (the executor's ledger records execution rulings)

- **Ruling: the write-back CAS keys on `updated_at`, as the carry says, and PATCH stops writing `config_json`.** Keying on `updated_at` makes the database refuse a superseded adapter's write. The retirement race no longer decides it, and that closes ADR-0026 point 4's reauth window. But a CAS alone does not stop a PATCH that read the row before a write-back from writing the old token back. So `PartitionRepository.UpdateAsync` must stop writing `config_json`, and reauth (the only config writer after add) gets its own two-column write. Keying on the token ciphertext was considered and not taken: after a PATCH it would keep the old instance's rotations, but it costs a stored-value comparison per write and changes nothing for any shipping provider. ADR-0030. Cost if wrong: after a PATCH, the old instance's rotations are no longer stored, which is the PATCH exposure ADR-0026 already accepted.
- **Ruling: carries 9 and 31 are closed by documented rulings plus a pinning fact, not by a behaviour change.** Counting a dedup reference as occupying its path is right, because promotion moves the object there (the same reason as carry 8). An enumeration its consumer abandons is `ok`, because the provider answered every page it was asked for. Cost if wrong: a refusal a user can resolve with a rename, and an `ok` count for a listing nobody finished.
- **Ruling: the folder-lease gap is closed (Task 3), not only restated.** The statement already exists (see "Carries checked and found closed"). The probe runs under the exclusive lease, so it is race-free in one process (ADR-0004). Cost if wrong: one indexed query per empty-folder delete offer.
- **Ruling: migration conflicts are per-blob skips.** Today a provider `StorageConflictException` during a drain is not a `PspsException` and fails the whole job. A Core `ConflictException` from the guard, added to both `IsSkippable` lists, turns it into a named skip and saves the byte copy. Cost if wrong: a drain finishes with a skip count instead of failing, and its result names the blob.
- **Ruling: a provider `423 Locked` is `retryable: true`; every other `StorageConflictException` stays `false`.** Keyed on `ProviderStatus`, so no adapter changes. Cost if wrong: a client retries a lock that does not clear, a few times.
- **Ruling: a missing copy-source bucket answers `NoSuchBucket` on both `CopyObject` and `UploadPartCopy`.** AWS does this, and so does the request-bucket path (`ObjectHandlers.MissingAsync`). The carry's "parity" is kept by changing both. Cost if wrong: one error code a client may branch on (FS §14.3 says it).
- **Ruling: `Dockerfile.dockerignore` becomes an allowlist instead of naming `psps.excalidraw`.** A committed file should not name a user's untracked local file. The Dockerfile copies only `global.json`, the `Directory.*` files, `psps.sln` and `src/`, so an allowlist keeps every other root file, tracked or not, out of the build context. Cost if wrong: a future `COPY` of a new path also needs a `!path` line, and the build fails loudly until it has one.
- **Ruling: OpenAPI tags with a duplicate name fail loudly instead of being kept.** OpenAPI requires unique tag names. A silent collapse was the defect; keeping both would emit an invalid document. Cost if wrong: one exception in a case that cannot occur today.
- **Ruling: workflow changes are checked with `actionlint` and local replays only.** No GitHub remote exists. The milestone record must not claim a run. Cost if wrong: a workflow bug surfaces on the first real tag, as `docs/RELEASE.md` already warns.
- **Ruling: the two `TimedGate` copies stay per adapter, edited identically.** M11 kept them apart so each adapter owns its HTTP timing. Sharing them would put HTTP plumbing in Core for two callers. Cost if wrong: a later fix must again be made twice. `TimedGateTests` covers both copies, so a drift fails a fact.
