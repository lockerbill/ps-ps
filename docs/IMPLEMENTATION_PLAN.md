# ps-ps — Implementation Plan

Version 1.0 · 2026-09-03

Ordered milestones for an AI coding agent. Each milestone is independently mergeable, ends with green CI, and has acceptance criteria that are checked by automated tests wherever possible. **FS** = FUNCTIONAL_SPEC.md, **DS** = DESIGN_SPEC.md. Do not start a milestone before the previous one's acceptance criteria pass; do not implement features from later milestones early "while you're there".

Working rules for every milestone:

- Every public behaviour gets a test in the layer DS §14 names for it before the milestone is called done.
- Keep the Core pure (DS §1 principle 1). If you need an HTTP or EF type in `Psps.Core`, you are in the wrong project.
- Update `docs/` when the implementation forces a deviation, and add an ADR if the deviation is a decision. Never silently diverge.
- Commit per milestone step with messages `M<n>.<step>: <what>`.

---

## M0 — Repository scaffold

Steps: create the solution and projects per DS §2; `Directory.Build.props` (net10.0, `<Nullable>enable`, `<TreatWarningsAsErrors>true`, `<ImplicitUsings>enable`, `<InvariantGlobalization>false` — ICU is required for NFC normalisation, ADR-0015); central package management; `.editorconfig` (file-scoped namespaces, 4 spaces); `ci.yml` running `dotnet build` + `dotnet test`; `deploy/Dockerfile` producing a runnable image that prints `psps --version`; `CLAUDE.md` already present at the root.

Acceptance: `dotnet test` passes with one placeholder test per test project; `docker build` succeeds; CI green.

## M1 — Namespace core, index, LocalFs adapter, basic REST + CLI

Steps:
1. `VirtualPath` / `ProviderPath` with full FS §3.1 validation and unit tests (unicode NFC, reserved names, volume/bucket-name rules, length limits).
2. `Psps.Index`: entities and migrations for `partitions`, `nodes`, `blobs`, `api_keys`, `settings`, `schema_meta` (other tables come with their milestones); pragmas; repositories for these.
3. Master key + `ISecretProtector` (DS §9.1). API key model, `psps auth key create` working against the data dir directly.
4. `IStorageAdapter` contract (DS §5) and the **contract test suite** skeleton; `LocalFs` adapter passing put/stat/list/read/range/move/copy/delete/folder tests (resumable comes in M3).
5. `NamespaceService`: mkdir -p, stat, list (paginated, cursor), move (file + folder without jobs yet: folder move does provider moves synchronously in M1, converted to a job in M6), copy, delete **permanent only** (trash arrives in M6).
6. `UploadService.PutAsync` single-shot per DS §6.1 *without* steps 7–9 (same-content, trash, dedup) — but with temp-name-then-move, checksum check and hashing; `DownloadService` with range support.
7. REST endpoints: `/healthz`, `/readyz`, `/v1/status` (basic), `/v1/files` list/stat/content GET/HEAD/PUT, `/v1/files/move`, `/v1/files/copy`, `/v1/folders`, `DELETE /v1/files` (permanent), `/v1/partitions` CRUD for `localfs` only, `/v1/auth/keys`. Auth middleware + scopes. Error envelope. OpenAPI.
8. `Psps.Client` + CLI: `serve`, `profile`, `status`, `ls`, `stat`, `cat`, `mkdir`, `mv`, `rm`, `cp` (single-shot), `partition add localfs|list|show|remove`, `auth key *`.
9. Integration tests: `WebApplicationFactory` fixture with a temp data dir and one LocalFs partition; round trips; auth failures; path validation via HTTP.

Acceptance: upload 1 000 files in nested folders via CLI, `ls -R` matches, download bytes identical, provider directory mirrors the tree under `ps-ps/`; `dotnet test` includes ≥ 60 tests; a 1 GiB file uploads and downloads with peak working set < 300 MiB (perf smoke test).

## M2 — Placement engine, rules, multiple partitions, quotas

Steps:
1. `PlacementEngine` (pure) with exhaustive table-driven unit tests for FS §5.4 (rules by prefix/glob/ext/size, tag expansion ordering, headroom, unknown size, override header, `fallback: fail`, exclusion).
2. `placement_rules` table; `GET/PUT /v1/rules` with validation; `GET /v1/rules/evaluate`; CLI `rules list|edit|import|export|test`.
3. `reservations` table and `ReservationService` (compare-and-update query, `owner_kind` request/upload/job), `used_bytes` accounting; startup reconciliation of reservations.
4. Fallback during the **prepare** step on `StorageQuotaExceededException` / `StorageUnavailableException` using `FaultyAdapter` in tests; capacity shrink on quota errors; correct `507`/`503` when the failure happens after the body is being read (no fallback, partition bookkeeping still applied).
5. Partition `state` handling (`active|readonly|disabled`), `priority`, `tags`, headroom settings, `PATCH /v1/partitions/{id}`; `X-Psps-Partition` response header on uploads; `/v1/status` totals; `GET/PATCH /v1/config` with the `settings` table and `IOptionsMonitor` refresh; CLI `config get|set`.
6. Health-check service (interval, breaker → `unreachable`, auto-recovery) with the `jobs` table introduced now in minimal form (kind `health-check` only) — or as a plain hosted service if simpler, *but* the `jobs` table schema must be created here as designed in DS §3.2.

Acceptance: FS §20 scenarios 1 and 2 pass as integration tests (three LocalFs partitions with capacity caps); `rules test` output matches the engine; killing the server mid-upload and restarting leaves `reserved_bytes` at 0.

## M3 — Resumable uploads, hashing, dedup

Steps:
1. `uploads` / `upload_parts` tables; `UploadSessionService` (DS §6.2) for REST: begin, ordered parts, `GET` status, complete, abort, TTL cleanup job; session state re-hydration per request; `LocalFs` resumable session in the contract suite (begin → write → `Serialize` → new adapter instance → `Resume` → complete).
2. `PartBufferService` with disk budget (DS §6.3) and out-of-order acceptance for REST (`409 PartOutOfOrder` when over budget); strict in-order forwarding.
3. Serialisable incremental SHA-256/MD5 (`Psps.Core.Hashing`, `hash_state` persisted per forwarded part), hashing streams; composite ETag computation; `X-Psps-Sha256` verification; `blobs.md5/etag/provider_hash` populated; same-content metadata-only overwrite (DS §6.1 step 7).
4. Dedup `reference` mode (DS §8.3): find-live-blob, reference nodes, holder rule and promotion on delete of the canonical node, `POST /v1/files/link`, `dedup.mode` setting; `stat` shows `canonical`/`refCount`. (Trash interactions are completed in M6.)
5. CLI `cp` uses resumable above `singleShotMaxBytes`, persists resume state, resumes on re-run; progress display; `--sha256`; CLI `sync` (one-way, size+mtime then hash, uses `/v1/files/link`).

Acceptance: FS §20 scenario 4 (kill at 40 %, resume) as an integration test using a cancellable client; scenario 6 (dedup, canonical promotion) as an integration test where the LocalFs directory is inspected to prove one physical file; part buffer never exceeds budget under a test that sends parts in reverse order.

## M4 — S3-compatible adapter

Steps:
1. `Psps.Adapters.S3` per DS §7.2 (config schema with `capacityBytes` required, prefix root, `HeadObject` stat, `ListObjectsV2` listing with synthesised folders, multipart `IUploadSession`, copy+delete move with `UploadPartCopy` multipart copy above 5 GiB, ETag-based provider hash, checksum settings).
2. Contract suite run against Testcontainers MinIO in CI.
3. Error mapping tests (NoSuchKey → NotFound, 403 → Auth, 503/SlowDown → RateLimited, bucket missing → Unavailable).
4. CLI `partition add s3 --endpoint --bucket --access-key --secret-key --capacity [--region --path-style]`.
5. Document tested settings for Cloudflare R2, AWS S3, Backblaze B2, MinIO in `docs/providers/s3.md`.

Acceptance: contract suite green on LocalFs and MinIO; an integration test mixes one MinIO partition and two LocalFs partitions and shows placement + fallback across them; a migrate-by-hand test (copy via CLI between partitions) is *not* required yet.

## M5 — S3-compatible API surface

Steps:
1. `s3_credentials` table; `psps auth s3 create|list|revoke`.
2. `SigV4Verifier` (header + presigned), AWS test vectors, recorded-request fixtures; `AwsChunkedDecoderStream` for `STREAMING-AWS4-HMAC-SHA256-PAYLOAD` and `STREAMING-UNSIGNED-PAYLOAD-TRAILER`.
3. `S3Router` + XML writers; bucket ops; `ListObjectsV2`/v1 with prefix/delimiter/continuation/start-after/encoding-type; `HeadObject`, `GetObject` (range, conditionals), `PutObject` (metadata, mtime, checksum headers, `x-amz-meta-psps-partition`), `CopyObject`, `DeleteObject`, `DeleteObjects`.
4. Multipart: `CreateMultipartUpload`, `UploadPart` (out-of-order via the part buffer only, `SlowDown` when over budget), `ListParts`, `ListMultipartUploads`, `CompleteMultipartUpload` (composite ETag, part validation), `AbortMultipartUpload`.
5. Tolerated no-ops and `NotImplemented` responses (FS §14.2); virtual-hosted-style addressing behind `s3.virtualHostBase`.
6. `Psps.S3Conformance` tests: rclone `copy/sync/check/lsl`, aws-cli `cp/sync/ls/rm/head-object`, .NET `TransferUtility` 200 MiB with concurrency 4 — all against LocalFs partitions.

Acceptance: FS §20 scenario 3 passes (rclone sync twice, second is a no-op; `rclone check` clean); aws-cli multipart upload of a 100 MiB file with default concurrency succeeds and its ETag matches what aws-cli computes; signature failures return `SignatureDoesNotMatch` with the canonical request in the error `StringToSign` fields as S3 does (helps users debug).

Evidence (`Psps.S3Conformance`, run 2026-09-09 against `rclone/rclone:latest` and `amazon/aws-cli:latest`
containers on a live server with three LocalFs partitions — **5 tests, all passing, 1 m 57 s**): FS §20
scenario 3 passes — `rclone check` reports `0 differences found` and the second `rclone sync` reports
`Transferred: 0 B / 0 B`, with `rclone lsl` returning every seeded size and mtime and `rclone copy` back
byte-identical; `rclone delete` of a subtree and `rclone purge` of the bucket both work. The aws-cli 100 MiB
multipart upload succeeds with the CLI's defaults and `head-object` returns
`c29198e7f44c95d5946e20120a1201c5-13`, the composite ETag computed independently from 8 MiB parts, with the
download back byte-identical and `sync`/`ls`/`rm`/`rb --force` all clean. `TransferUtility` round-trips
200 MiB with concurrency 4 against a 64 MiB part buffer, SHA-256 equal, peak working set under 300 MiB.
`SignatureDoesNotMatch` bodies are covered by
`S3AuthTests.A_bad_signature_is_SignatureDoesNotMatch_and_shows_what_was_signed_but_never_the_secret`.
The first run failed 3 of the 5 and found four compatibility defects (folder addressing, a checksum header
on a ranged read, directory-marker deletes, and `GetBucketVersioning` reporting `Suspended`); all four are
fixed and recorded in `docs/superpowers/plans/2026-09-07-m5-s3-api.md` §"Acceptance". `rclone mount` and
`s3cmd` (FS §14.4) are verified by hand, not in the suite.

## M6 — Trash, overwrite semantics, jobs framework

Steps:
1. `JobRunner` + `SchedulerService` (DS §8.9) with checkpointing, per-partition exclusivity, singletons, path locks (`locked_prefixes_json` enforced in the write path), cancel; `GET /v1/jobs`, `cancel`; CLI `jobs list|show|cancel|watch`. Convert folder move/copy/delete to jobs (`202` + job id when subtree has > 0 files) with old-folder cleanup; `upload-cleanup` job (expired sessions, part buffer, `.psps-upload-*` temporaries).
2. `TrashService` (DS §8.4): delete → trash, overwrite → trash previous, `.psps-trash/<nodeId>/<name>` layout with `.psps-meta.json` sidecar, restore (with conflict handling), purge, `trash-purge` scheduled job, `trash.retention` setting, `permanent=true` requiring admin; S3 `DeleteObject` → trash.
3. Dedup ↔ trash interaction tests covering every case in DS §8.3 (holder promotion, restore as reference, restore as new canonical, purge of a holder with remaining references, last-reference purge deletes the object).
4. CLI `trash list|restore|purge|delete`.

Acceptance: FS §20 scenario 5 (with retention set to seconds in test config); trashed bytes counted in `used_bytes`; **overwrite is crash-safe: the previous content is in the trash before the new object is committed**, so a failed index commit after the temp object has been moved into place can no longer destroy it (the M3 interim behaviour — carried from the M3 review, finding I6 — logs "object and index are inconsistent" and the old content is already gone); a folder delete of 5 000 files runs as a job that resumes correctly after a server restart mid-way (integration test disposes and recreates the factory).

**Done.** Evidence, criterion by criterion, is the Acceptance table in `docs/superpowers/plans/2026-09-11-m6-trash-jobs.md`: scenario 5 and the `used_bytes` rule in `tests/Psps.Server.Tests/Acceptance/Scenario5TrashTests.cs` (`trash.retention = 00:00:02`, the cron driven through `SchedulerService.RunOnceAsync`, the listing and the `restore --to` through the real `psps trash` CLI); crash safety in `Acceptance/OverwriteCrashSafetyTests.cs` (a `localfs-faulty` partition faulted on the step-10 move alone → 503, the previous content restorable from the trash, the orphaned `.psps-upload-*` swept by `upload-cleanup` and nothing else touched) plus `Psps.Core.Tests/Services/UploadCommitterTrashTests` for the index-commit half, which no HTTP request can reach; the 5 000-file folder delete across a restart in `Acceptance/FolderJobsTests` (`Category=Perf`); S3 deletes and overwrites reaching the trash in `S3/S3ObjectTests`; and a digest-rejected overwrite leaving both the previous content and an empty trash in `Acceptance/RejectedDigestOverwriteTests.cs`. Gate: `dotnet build -warnaserror` clean, `dotnet test` 1840 / 1805 passed / 35 Live skips, conformance 5 / 5.

## M7 — Google Drive adapter

Steps:
1. `Psps.Adapters.GoogleDrive` per DS §7.3: OAuth (`IOAuthFlow` abstraction + CLI loopback listener), config schema with secret marking, folder id cache with per-path locks, resumable upload session with 256 KiB alignment and resume probing, quota, move/copy/delete, list (paged, `fields` minimal), duplicate-name policy, md5/sha256 checksums.
2. Global per-client-id rate limiter shared by all Drive partitions.
3. `partition reauth` flow; `auth_failure` surfacing; `unreachable` on invalid_grant.
4. Live contract tests gated by `PSPS_LIVE_GDRIVE_CONFIG`; recorded-HTTP unit tests for the resumable protocol edge cases (308 Resume Incomplete with `Range`, 5xx mid-upload, 404 session expiry → restart).
5. `docs/providers/gdrive.md`: creating the OAuth client, scopes, publishing the app to avoid 7-day tokens.

Acceptance: live contract suite green against two real Gmail accounts; a 2 GiB resumable upload survives a forced server restart after 30 % and completes with matching SHA-256; FS §20 scenario 11 (revoked grant) verified manually and documented.

**Evidence.** Criterion by criterion, the Acceptance table in `docs/superpowers/plans/2026-09-13-m7-google-drive.md`.
The recorded/scripted-HTTP edge cases are green in CI (`tests/Psps.Adapters.Contract/GoogleDrive`: 308 with
`Range`, 5xx mid-upload, 404/410 on a session URI → `StorageSessionLostException` → 410 `UploadExpired`,
and the probe-rewind skip-ahead of ADR-0017). Scenario 11's mechanics are green in CI as
`tests/Psps.Server.Tests/Acceptance/Scenario11RevokedGrantTests.cs`: a Drive-kinded partition whose health
probe THROWS the `StorageAuthException` that `invalid_grant` maps to — which is what
`GoogleDriveAdapter.CheckHealthAsync` now does with a refused credential, every other failure still being
reported as `HealthResult(Ok: false)` — flips to `unreachable`/`authFailure: true` on the first failed
background sweep, within one `health.interval` (in
`GET /v1/partitions/{id}` and in `GET /v1/status`), its reads answer `503 PartitionUnavailable`, a second Drive
partition keeps serving and keeps taking uploads, and `reauth` + `reauth/complete` restore it to `active`.
`docs/providers/gdrive.md` covers the OAuth client, the scopes and why publishing matters, and carries the
manual half of scenario 11 with a table to record the observed timings in. Gate:
`dotnet build -warnaserror` clean, `dotnet test -- --filter-not-trait Category=Conformance
--filter-not-trait Category=Perf` 2116 / 2038 passed / 78 Live-gated skips.

**Gap.** The two live criteria — the contract suite against a real account
(`tests/Psps.Adapters.Live/GoogleDrive/GdriveLiveContractTests.cs`) and the 2 GiB restart-resume
(`tests/Psps.Server.Tests/Live/GdriveRestartResumeTests.cs`) — are written, compile and skip cleanly, but no
Google credentials exist in the environment M7 was built in, so neither has been run. Both are gated on
`PSPS_LIVE_GDRIVE_CONFIG`; the commands and the JSON shape are in `docs/providers/gdrive.md`
("Live verification"). Scenario 11 against a really revoked grant is likewise still to be run by hand.

## M8 — Migration, drain, rebalance, integrity scrub, index snapshot/restore/rescan

Steps:
1. `MigrateBlob` (DS §8.6) as a job; `POST /v1/files/migrate`; CLI `migrate`.
2. Drain state + job (including trashed holders, DS §8.6); `drained` flag; remove-after-drain; `--force` removal semantics.
3. `RebalanceService` plans (`rules`, `even`), `rebalance_plans` table, apply job with checkpoints, `jobs.maxBytesPerSecond` governor; CLI `rebalance plan|apply`.
4. `IntegrityService` scrub (metadata/full/sample), provider hash algorithms (QuickXor, Dropbox hash, composite ETag) with test vectors, `blobs.verify_*`, `integrity` in listings, `GET /v1/integrity/issues`; scheduled scrubs; CLI `scrub`, `integrity list`.
5. Index snapshot job (`VACUUM INTO`, gzip, upload to tagged partitions, retention), `index_snapshots`; `psps index snapshot|list`; restore bootstrap (`psps index restore --from s3|localfs …`, `PSPS_RESTORE_FROM`), master-key fingerprint check; rescan job with import/missing/mismatch/conflict handling and `.psps-*` special folders; `psps index rescan|rebuild`.

Acceptance: FS §20 scenarios 7, 8, 9 as integration tests (scenario 8 using a LocalFs "provider" as the snapshot target and a fresh data dir); rebalance `even` on three uneven LocalFs partitions brings fill ratios within 2 %; scrub detects a byte flipped directly on disk.

**Done.** Evidence, criterion by criterion, is the Acceptance table in
`docs/superpowers/plans/2026-09-16-m8-migration-integrity-index.md`: scenarios 7, 8 and 9 in
`tests/Psps.Server.Tests/Acceptance/{Scenario7DrainTests,Scenario8RestoreTests,Scenario9ScrubTests}.cs`, the
`even` rebalance in `Acceptance/RebalanceEvenTests.cs`, the on-disk byte flip in the scenario 9 test and in
`Psps.Core.Tests/Jobs/ScrubJobTests.A_full_scrub_catches_a_byte_flipped_behind_our_back`, and the QuickXor and
Dropbox vectors in `Psps.Core.Tests/Hashing/`. `BlobMigrator` is the one cross-partition mover (a
compare-and-swap commit, a hash checked on the wire, a best-effort source delete), and `migrate`, `drain` and
`rebalance` all go through it. The milestone close-out also landed the M6/M7 carries: the cron baseline is
persisted per entry in `settings` (`scheduler.lastTick.<entry>`), so a restart across a boundary runs the
sweep it missed — once; `POST /v1/jobs/{id}/requeue` (`psps jobs requeue`) re-queues a failed or cancelled job
from its checkpoint; a bodyless `POST /v1/trash/{id}/restore` is accepted; a purge removes the emptied trash
slot directory; and the S3 and Drive adapters dispose their Polly pipelines. Gate:
`dotnet build -warnaserror` clean, `dotnet test -- --filter-not-trait Category=Conformance
--filter-not-trait Category=Perf` 2600 / 2522 passed / 78 Live-gated skips.

**Gap.** Nothing in M8 is live-gated, but two M7 gaps still are and M8 did not change them: the Drive live
contract suite and the 2 GiB restart-resume both need `PSPS_LIVE_GDRIVE_CONFIG`. `psps index restore` is
implemented for `localfs` and `s3` only — Drive, OneDrive and Dropbox need an OAuth grant a fresh CLI does not
hold (see the ruling list in the M8 plan); `PSPS_RESTORE_FROM` covers a gzip fetched by hand from any of them.

## M9 — Share links

Steps: `shares` table, `ShareService` (DS §8.5), `POST/GET/DELETE /v1/shares`, public `/s/{token}` with range/conditional/Content-Disposition, password (Argon2id), max downloads, expiry, revocation, rate limiting and lockout (DS §9.4), node-following behaviour with trash; CLI `share create|list|revoke`.

Acceptance: FS §20 scenario 10; rate limiter returns 429 after the configured burst in an integration test; a share on a trashed file returns 404 and works again after restore.

**Done.** Evidence, criterion by criterion, is the Acceptance table in
`docs/superpowers/plans/2026-09-18-m9-share-links.md`: scenario 10 end to end through the CLI and anonymous
HTTP in `tests/Psps.Server.Tests/Acceptance/Scenario10ShareTests.cs`, which also carries the 429-after-the-
burst and trashed-then-restored facts at the scenario level, with the finer-grained versions in
`Api/ShareRateLimitTests.cs` and `Api/SharePublicEndpointTests.cs`. A share is a `shares` row holding only the
token's SHA-256 and an Argon2id PHC password hash, so a link's URL exists exactly once, in the `POST
/v1/shares` response, and `RequestPathRedactionEnricher` keeps the token out of the access log as well. The
public `/s/{token}` route is the same streaming path as `/v1/files/content` (`ContentStreaming`, extracted
from `FilesEndpoints`), anonymous, with range, conditionals, `Content-Disposition: attachment`, the two
security headers on every answer including the error ones, and one identical `404 share not found` for a
token that is unknown, malformed, revoked, expired, exhausted or dangling. A download is counted by one
atomic conditional update, so two requests racing for the last permit cannot both win; `HEAD` and `304` never
count. Per-IP and per-token limits are one chained global `PartitionedRateLimiter` that no-ops for every
endpoint without the share route's marker, and ten wrong passwords lock a share for fifteen minutes. The
milestone also closed the M8 carry: `PartitionService.AddAsync` now skips its initial rescan with a Warning
while a `drain` is queued or running (FS §4.4). Gate: `dotnet build -warnaserror` clean,
`dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf`
2771 / 2693 passed / 78 Live-gated skips.

**Notes for operators.**

- **Rollback is one-way for every live link.** The `shares` migration's `Down()` drops the `shares` table.
  Because the index stores only each token's SHA-256 and never the token, a down-migration destroys every
  live share link irrecoverably: re-applying `Up()` gives an empty table, and every link that was handed out
  can only be re-minted (with a new URL). This is correct — a token nobody can read back is the point — but
  it is a different rollback story from every migration before it, where a `Down()` loses structure and not
  secrets, so it should not be discovered by accident.
- **The truncated-stream log line renamed its subject property.** `ContentStreaming.CopyAsync` logs
  "Adapter stream for {Subject} ended early; aborting the response". The property was `{Path}` while the code
  lived in `FilesEndpoints`; it became `{Subject}` when the helper was extracted, because on `/s/{token}` it
  carries a share id and the user's path is not the anonymous caller's to have. Anything querying that line
  by property name has to follow the rename.
- **The per-IP share limit needs `server.trustedProxies`.** Behind a reverse proxy with that list empty,
  every `/s/{token}` request keys to the proxy and `share.rateLimitPerMinute` becomes one global budget
  (FS §10, §18, DS §9.4). The server now logs one Warning at startup when `server.publicUrl` is set while
  `server.trustedProxies` is empty.

**Gap.** Nothing in M9 is live-gated, and the M7 gaps are unchanged: the Drive live contract suite and the
2 GiB restart-resume both still need `PSPS_LIVE_GDRIVE_CONFIG`, and `psps index restore` remains implemented
for `localfs` and `s3` only. Folder shares stay an M11 stretch item (FS §10 shares one file); the share URL
falls back to the request's scheme and host, with one Warning, when `server.publicUrl` is unset.

## M10 — OneDrive and Dropbox adapters

Steps: implement DS §7.4 and §7.5 including OAuth flows, upload sessions with fragment alignment (OneDrive 320 KiB; Dropbox sequential ≤ 150 MiB), quota, async copy polling (OneDrive), case-insensitivity guard (Dropbox), hash capabilities; CLI `partition add onedrive|dropbox`; provider docs; live contract tests env-gated.

Acceptance: live contract suite green on one account each; a mixed deployment (Drive + R2 + OneDrive + Dropbox + LocalFs) passes a manual run of FS §20 scenarios 1–3, 7 documented in `docs/providers/README.md` with the observed throughput numbers.

**Done.** Both adapters are complete: OneDrive (config/client/errors/pipeline/operations, the 320 KiB
resumable session `OneDriveUploadSession`, `psps partition add onedrive`, `--tenant`, `docs/providers/onedrive.md`)
and Dropbox (config/client/errors/pipeline/operations, the 150 MiB sequential `DropboxUploadSession`,
`psps partition add dropbox --app-key/--app-secret`, `docs/providers/dropbox.md`), both authorising with PKCE
for a public OAuth client (`OAuthStart.FlowState`, ADR-0022) through the same server-side flow Drive uses
(ADR-0020). Evidence, criterion by criterion, is the Acceptance table in
`docs/superpowers/plans/2026-09-21-m10-onedrive-dropbox.md`. The scripted-HTTP contract suites are green in CI
(`tests/Psps.Adapters.Contract/{OneDrive,Dropbox}`: 401 replay, `Retry-After`, resumable fragments/sessions,
session-expiry → `UploadExpired`, the adopted-completion and `correct_offset` rewind paths). `AdapterCapabilities.RequiresUploadLength`
(ADR-0023) and the case-insensitive sibling guard (DS §7.5, applied in `UploadPreparer.PrepareOneAsync`) are
Core-level additions both adapters exercise for real: OneDrive declares the former (Graph's fragment protocol
needs the whole size up front) and neither adapter declares `CaseSensitive`. `docs/providers/README.md` (new
in this task) is the cross-provider matrix — capabilities, provider hash kind, upload cut-off/chunking, quota
source, case sensitivity, declared-size requirement, provider-delete behaviour and the live-test variable, for
all five adapters — plus the manual FS §20 runbook.

`tests/Psps.Server.Tests/Acceptance/MixedDeploymentTests.cs` is the CI-runnable half of the mixed-deployment
acceptance criterion: five partitions of four KINDS (two LocalFs, plus `gdrive`/`onedrive`/`dropbox` fakes
registered through `AdapterFactoryOverrides`, one declaring `RequiresUploadLength` and one with
`CaseSensitive` suppressed) prove FS §20 scenario 1's shape (free-space-descending placement, no partition
ever exceeds capacity, `GET /v1/status` sums correctly, and the `X-Psps-Partition` override), scenario 2's
shape (a rule's sole target, `507 InsufficientStorage` once it is full, and the same fallback shape for a
declared-size filter — an unknown-size upload skips the partition that requires one and lands on another
rather than failing), and scenario 7 (draining one partition migrates every blob onto a DIFFERENT provider
kind, with paths unchanged and a share created before the drain still serving the same bytes at the same URL
after it).

DS §7.6 already recorded the widened OneDrive hash-kind rule (business/documentLibrary → `quickxor`, personal
→ `sha256`, decided by the one-time drive probe in `CreateAsync`) from Task 4's own pass over that section —
re-checked in this task and needs no further change.

**Carried in from M9, closed by Task 1** (commit range `bb2c162..9ddd922`, task review clean — each item
reviewed on its own, not folded into another change):

1. **The S3 presigned `X-Amz-Signature` reaches the access log.** A presigned S3 URL carries a live credential in its query string, and `RequestPathRedactionEnricher` redacts by value only under `/s/`, so a presigned request writes its signature into a file on disk. This is the same class of leak M9 closed for share tokens — the difference is only which surface it is on — and it is the one remaining place a live credential is written to the log.
2. **A uniform error surface on `/s/{token}`.** FS §10 says every dead end on the public route is an identical `404 share not found`, but `DownloadService.ResolveContentAsync` can still reach an anonymous caller with `BlobNotFoundException("Blob 'bl_…' not found.")` (code `BlobNotFound`, not `NotFound`) or `NotFoundException("Partition 'pt_…' not found.")`, and an adapter `StorageException` answers `502` carrying `details.provider`. All three need an FK-violating index state, so none is urgent; one defensive `catch (PspsException) when (…) → NotFoundException(GoneMessage)` in `SharePublicEndpoints.ServeAsync`, carefully written so the deliberate `503` still gets through, would close the class.
3. Everything the M9 whole-branch review ruled "carry": the whole-row `ShareRepository.UpdateAsync`, the `ShareToken`/`ApiKeyFormat` mirroring, the `InMemoryIndex` cursor split, the `ShareLockout` sweep threshold and its `Count` cost, the `ShareService.ListAsync` N+1, the missing log-readback test, the `/s/a/b` enricher over-redaction, the `Math.Max(1, …)` floor in the limiter, the duplicated 304/416 blocks, `Task.Delay(50)` in the revoke test, and `POST /v1/partitions` answering `201`. The intermittent `JobsApiTests.An_enqueued_job_appears_in_the_list_with_its_params_and_progress` (an M8 progress race) is carried with them.
4. **`CapturingLogSink.Shared` loses a host's own log lines under full-suite parallelism.** The sink is process-wide and `UseSerilog` reassigns the global `Log.Logger` on every host build (`PspsServer.cs:110`), so a test can capture other classes' lines and miss its own — observed once as a spurious failure of `SharePublicEndpointTests.The_access_log_records_neither_the_token_nor_the_password`, which passes in isolation and on re-run. Whoever fixes the sink must also re-check `tests/Psps.Server.Tests/Hosting/TrustedProxyWarningTests.cs`: its positive case reads back through `TextSince` the same way and is exposed to the same line loss. Giving each case a unique `publicUrl` cures misattribution, not loss. Its negative case fails safe (a lost line reads as "not warned", which is what it asserts).

**Gap.** No live account exists in the environment M10 was built in for any of Drive, OneDrive, Dropbox or an
S3-compatible bucket (R2), so three things remain unrun and are recorded rather than faked: the OneDrive live
contract suite (`PSPS_LIVE_ONEDRIVE_CONFIG`), the Dropbox live contract suite (`PSPS_LIVE_DROPBOX_CONFIG`),
and the manual mixed-deployment runbook (FS §20 scenario 3's rclone pass and the throughput table) in
`docs/providers/README.md`. Each provider doc's "Live verification" table and `docs/providers/README.md`'s
runbook give the exact commands. Both provider docs also flag the one thing that genuinely needs a real
tenant/app to confirm: whether the registered loopback redirect URI (`http://127.0.0.1/callback/`, no port)
matches what Entra ID and Dropbox actually redirect to.

**Final whole-branch review (M10.11).** Fixed before the milestone closed:

- *A provider delete outside FS §7 (critical).* A move, rename or copy onto a name differing only by case from
  a DIFFERENT live sibling (`/x/notes.txt` → `/x/report.txt` beside `/x/Report.txt`) passed Core's ordinal
  index check, and the Drive, OneDrive and Dropbox destination clearing then found `Report.txt` through the
  provider's case-insensitive lookup and deleted it. Every adapter's clearing now compares the occupant's
  provider-reported leaf name (NFC) with the destination's ordinally and refuses a case-only occupant with a
  `StorageConflictException`, deleting nothing; OneDrive's move `PATCH` and copy now send
  `conflictBehavior: fail` instead of `replace`, so no overwrite happens server-side where the adapter cannot
  judge it, and its clearing gained the moved-item-is-the-occupant guard Dropbox already had. FS §7, DS §7.3–7.5
  and ADR-0021 (amended in place) say so.
- `NodeRepositoryRangeTests`, `CliTests` and `HostingConfigurationTests` cleared every SQLite pool in the
  process (`ClearAllPools`), the pattern `SqliteFixture` documents as a process-wide deadlock under parallel
  test classes — the likely cause of the `Psps.Index.Tests` hang seen once; all three now clear only their own
  pool.
- `docs/providers/README.md` claimed Drive authorises with PKCE and holds no client secret; Drive is a
  confidential client.
- `docs/providers/onedrive.md` now says that a server running longer than 90 days loses its OneDrive grants on
  restart (rotated refresh tokens are held in memory only) and that Dropbox's do not rotate.
- Minors: `RefreshTokenSource` uses the shared `OAuthExchangeErrors.ParseRefusal`; `ChunkAligner`'s doc and
  messages are provider-neutral; ADR-0023 no longer cites a plan task; `GoogleDriveOAuthFlow` treats an
  `HttpClient` timeout as a failure (an auth failure on the exchange, a null account email on the lookup)
  rather than letting it escape as a cancellation.

**Carries into M11:**

- **Persist rotated refresh tokens.** An `onRotated` callback from `RefreshTokenSource` that `PartitionService`
  writes back encrypted. OneDrive-critical: Entra rotates on every refresh, so after 90 days' uptime the stored
  token is dead and a restart needs `psps partition reauth` for every OneDrive partition.
- **`DeleteFolderIfEmptyAsync` list-then-delete race** (Drive, OneDrive, Dropbox; callers
  `BlobService.cs:397`, `NamespaceService.cs:630`; pre-existing since M7): a per-partition folder-scoped lease
  in `LeasedAdapter` — shared for `EnsureFolder`/`Put`/`BeginUpload`/`Move`/`Copy` on any ancestor, exclusive
  for `DeleteFolderIfEmptyAsync` — with an ADR.
- **Upload response timer and bounded error bodies:** a response-wait timer once an upload body is fully sent,
  and bounded error-body reads after headers, in both `OneDriveClient` and `DropboxClient`.
- **A Core-level case guard for move, copy and folder move**, answering a clean `409` before the provider is
  touched — today the adapters' refusal surfaces as a `502` provider error. It includes the folder variant:
  `EnsureFolderAsync` treats `nameAlreadyExists`/`path/conflict/folder` as success, silently merging `/Docs`
  and `/docs`; and the upload guard compares the leaf only. Pair it with a deliberate
  `StorageConflictException` → `409 Conflict` mapping in FS §15 (with facts for the existing conflict paths),
  and state in FS §15 what a case-only collision answers.
- Drive `CopyAsync` (`exceptFileId: null`) still deletes its own source when the destination is the source's
  exact name; no Core caller reaches it (Core copies to a temporary, then moves), but it should refuse the way
  OneDrive and Dropbox now do. The three adapters each keep a private `Nfc` helper; one Core helper (ADR-0015)
  would stop them drifting.
- **Clocks and `Retry-After`:** the attempt-timeout CTS and `OneDriveErrors.RetryAfterOf` use the real clock,
  not the pipeline's `TimeProvider`; `OneDriveAdapter.AwaitCopyAsync` ignores `Retry-After` while polling.
- A retried OneDrive `POST …/copy` is not idempotent (a duplicate answers `nameAlreadyExists`; nothing lost).
- OneDrive `PutAsync` fails a put whose bytes landed when the follow-up mtime `PATCH` fails (the
  upload-cleanup job sweeps the temporary) — a live question.
- LocalFs `StatAsync` is O(entries) on case-insensitive hosts (one DS §7.1 sentence), and the case-spelling
  contract fact skips on CI adapters (a note in DS §5).
- Test and CLI quality: the third near-verbatim `BuildAdd*` CLI action body; `StartFlowOrDiscard` has no fact;
  the Dropbox missing-client hint says `appKey` while REST `oauth/start` carries `clientId`; the live
  `DropboxCaseGuardTests.DisposeAsync` should tolerate a 404; the 320 MiB live fact holds ~640 MiB in memory.
- Carried from earlier M10 tasks and not re-triaged: `GoogleDriveUploadSession`'s session URI lacks the
  absolute-HTTPS check OneDrive's session got; `OAuthClientFields` keeps Dropbox's `appKey`/`appSecret` field
  names in Core, hand-mirrored in the test-only `FakeOAuthAdapterFactory.BuildSchema`.
- **Watch:** `OneDriveListingTests.An_empty_folder_yields_nothing` flaked once with no cause found in the code
  — loop-run it before acting. Also watch a one-off `Scenario5TrashTests` teardown lock ("psps.db in use")
  after the pool-clearing change: removing `ClearAllPools` stops masking a connection still checked out at
  disposal; if it recurs, the fix is in `PspsFactory` (await the host's background work before the delete).
- **Live-only open questions** (unchanged; every OneDrive/Dropbox/Drive live suite and the mixed-deployment
  runbook need real accounts): whether Graph answers `nameAlreadyExists` to a `conflictBehavior: fail` move and
  copy and accepts a case-only rename (and whether `move_v2` does), whether a `503` always carries
  `Retry-After`, the `parentReference` shape on an explicit SharePoint `driveId`, whether a
  `fileSystemInfo.lastModifiedDateTime` PATCH sticks on SharePoint, zero-byte OneDrive session completion, the
  OneDrive `202` `nextExpectedRanges` start check, and the Dropbox 320 MiB resumable round-trip.
- `deploy/docker-compose.yml` and `deploy/Caddyfile` do not exist yet (M11 step 1) — this milestone's runbook
  documents adding OneDrive/Dropbox partitions by hand against the dev Compose profile as a note for whoever
  writes that file. Box (DS §7.7) remains explicitly deferred to M11 per the design spec.

## M11 — Deployment, hardening, release

Steps:
1. `docker-compose.yml` + `Caddyfile` (DS §12), `PSPS_SEED_PARTITIONS` dev seeding, `deploy/README.md` (VPS walkthrough: DNS, Caddy, volumes, backups of `master.key`).
2. Prometheus metrics, `/metrics`, log redaction tests, security headers, `dotnet list package --vulnerable` and Semgrep in CI, dependency review.
3. Multi-arch image build on tag; CLI native binaries (win-x64, osx-arm64, linux-x64) via self-contained single-file publish (ADR-0029: AOT refused — `serve` pulls in ASP.NET Core, EF Core, AWSSDK and Google.Apis, none AOT-clean).
4. Final pass on docs: OpenAPI published, `README.md` quick start, all FS §20 scenarios listed with the test that covers each or "manual".
5. Stretch: Box adapter; folder shares; S3 `UploadPartCopy` on the API surface.

Acceptance: a fresh VPS with Docker reaches a working HTTPS proxy in under 15 minutes following `deploy/README.md`; the release checklist (live tests, conformance, perf smoke) is green.

**Done, with recorded gaps** (the VPS walk and every live suite; see **Gap** below). The Acceptance table in
`docs/superpowers/plans/2026-09-26-m11-deployment-hardening-release.md` gives the evidence, criterion by
criterion. The work is eleven plan tasks, from `15475b7` (after the plan commit `1d25f44`) to this record's commit,
and every task review ended clean. Evidence, step by step:

1. **Compose, Caddy, seeding, runbook** (Task 5, `5bfea56`/`dec4cdd`, ADR-0027). `deploy/docker-compose.yml`
   has a `prod` profile (`psps` behind Caddy, no published port) and a `dev` profile (MinIO, `minio-init`,
   and `psps-dev` seeded with `local-a`, `local-b` and `minio`). A Compose profile cannot vary one service's
   environment, so `psps` and `psps-dev` are two services with one network alias. `psps-net` is dual stack
   with Caddy at fixed addresses, and those addresses are the trusted proxies. `deploy/Caddyfile` does
   automatic TLS and HSTS and hides `/metrics`. `deploy/README.md` is the VPS runbook: DNS (with an
   IPv4-only fallback), `.env`, volumes, the `master.key` backup (the server refuses to start without the
   original key), an empty timing table, and scraping metrics. `PSPS_SEED_PARTITIONS` creates missing names
   on every start, never changes existing ones, stores secrets encrypted, and fails startup on a bad seed.
   CI's `compose-smoke` job brings the dev stack up and checks it. It was replayed locally for this record
   (the M11 plan's Acceptance table has the numbers).
2. **Hardening** (Tasks 6 and 7, `8d96110`, `c80e16f`/`34d5b12`, ADR-0028). `GET /metrics` exposes exactly
   DS §13's seven families from a per-host registry. `route` is a route template or an S3 operation name,
   never a path, key or query. The endpoint needs an `ro` key unless `metrics.allowAnonymous` is set. Core
   meters through `IPspsMetrics` and a `MeteredAdapter` decorator, and stays metrics-free.
   `SecurityHeadersMiddleware` sets `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`
   on every answer. HSTS is Caddy's job. Log redaction now walks nested properties, with facts that secrets never
   reach a log line while the identifiers an operator needs survive. Forwarded headers are trusted only from
   configured proxies: the framework's default loopback network is cleared and IPv4-mapped peers are
   folded. CI's `security` job runs Semgrep (`p/csharp`, `p/secrets`, `--error`), the vulnerable-package
   check and dependency review. Semgrep's first pass found one real SQL-string build (`VACUUM INTO`, now a
   bound parameter). Task 7 also moved the MinIO test image to `pgsty/minio`, because `minio/minio` is gone
   from Docker Hub, which would have made the MinIO contract tests skip silently on a fresh runner.
3. **Release** (Task 8, `56566a5`/`0991b0d`, ADR-0029). `.github/workflows/release.yml` runs on a `v*` tag.
   It runs the gate, then CLI self-contained single-file binaries for `win-x64`, `osx-arm64` and
   `linux-x64`, then the `linux/amd64`+`linux/arm64` image on ghcr.io, then a GitHub release with
   `SHA256SUMS`, `openapi-v1.json` and a deploy bundle. A pre-release tag never moves `:latest`. Binaries
   report exactly `X.Y.Z` (`VersionTests`, `Category=Release`). `.github/workflows/live.yml` is a manual
   dispatch with one secret per provider.
4. **Docs** (Task 9, `cfb10ab`/`565645c`). `docs/openapi/v1.json` is committed and guarded by a drift test.
   `info.version` is `v1`, so the file changes only when the API does. The `README.md` quick start's
   admin-key generator always yields a valid key. `docs/ACCEPTANCE.md` maps every FS §20 scenario to its
   test or its manual procedure, and a test guards that mapping. `docs/RELEASE.md` is the checklist, and its
   log holds this run.
5. **Stretch** (Task 10, `f320e11`). S3 `UploadPartCopy` is implemented through the same ordered part
   pipeline as `UploadPart`. `aws s3 cp` between keys now copies large objects server-side. A non-`null`
   `versionId` on `x-amz-copy-source` is now refused for `CopyObject` too; it used to be silently ignored.
   **Box and folder shares are post-v1** (the plan's ruling; DS §15).

This task's own runs: `Scenario5TrashTests` 20/20 with no teardown lock, so `PspsFactory` is unchanged; the
gate; `Category=Release` 1/1; `Category=Perf` 3/3 (the 1 GiB transfer's test process peaked at 163.4 MiB and
TransferUtility's at 194 MiB, both under DS §14's 300 MiB); `Category=Conformance` 6/6 with
`PSPS_REQUIRE_DOCKER=1`; `dotnet list package --vulnerable --include-transitive` clean on all 16 projects;
the ci.yml Semgrep command; an OpenAPI regeneration with an empty diff; and the dev Compose profile up with
the smoke checks green and then `down -v`.

Semgrep's first run found one blocking finding. The telegram-token rule matched the deliberately
undecryptable `enc:v1:AAAA…` constant in `tests/Psps.Server.Tests/Logging/SecretsNeverLoggedTests.cs`, which
`34d5b12` added after Task 7's clean scan, so CI's `security` job would have failed on it. It is suppressed
with a reasoned `nosemgrep` line in this commit, and the re-run found 0 findings in 908 files.

**Carried in from M10, ticked** (the plan's "Carried into M11" list):

1. Persist rotated refresh tokens: **closed**, Task 1 (`15475b7`, ADR-0026). A targeted single-field update
   leaves `partitions.updated_at` alone, so the live adapter is kept. A retired adapter never writes back.
2. `DeleteFolderIfEmptyAsync` list-then-delete race: **closed**, Task 3 (`e728113`, ADR-0024). The fix is an
   in-process folder lease in `LeasedAdapter`.
3. Upload response timer and bounded error bodies: **closed**, Task 4 (`f5883d6`/`8d47854`).
4. Core case guard for move, copy and folder move, plus the `EnsureFolderAsync` merge, the segment-wise
   upload guard and `StorageConflictException` → `409`: **closed**, Task 2 (`1b01932`/`f222314`, ADR-0025).
   A case-only rename of a folder that holds content on a case-insensitive partition is refused with `409`.
5. Drive `CopyAsync` self-name refusal and one Core `Nfc` helper: **closed**, Task 2.
6. Clocks and `Retry-After`: **closed**, Task 4.
7. OneDrive copy-retry non-idempotence: **closed as documented behaviour** (DS §7.4), Task 4.
8. OneDrive `PutAsync` failing when the follow-up mtime `PATCH` fails: **still a live question**. It needs a
   real tenant to see how often the `PATCH` fails and whether it sticks on SharePoint (listed below).
9. LocalFs `StatAsync` O(entries) on case-insensitive hosts (DS §7.1) and the CI skip of the case-spelling
   contract fact (DS §5): **closed**, Task 4.
10. Test and CLI quality (one `BuildAddOAuth`, a `StartFlowOrDiscard` fact, the Dropbox hint naming
    `clientId` and `appKey`, the live Dropbox teardown tolerating 404, the 320 MiB live fact streaming):
    **closed**, Task 1.
11. Drive session-URI absolute-HTTPS check and `OAuthClientFields` provider aliases: **closed**, Task 1.
12. Watch items: **closed**. `OneDriveListingTests.An_empty_folder_yields_nothing` passed 50/50 (Task 4).
    `Scenario5TrashTests` passed 20/20 (this task). Neither needed a code change.

**Rulings of note.** ADR-0024 (the folder lease), ADR-0025 (case-only collisions answer `409`), ADR-0026
(rotated refresh tokens are written back), ADR-0027 (Compose profiles pick the server service), ADR-0028
(metrics endpoint authentication) and ADR-0029 (the CLI ships self-contained single-file, not AOT). The
plan's text numbered metrics auth 0027 and the CLI ADR 0028. Task 5 took 0027, so those two became 0028 and
0029 (ledger ruling R8), and every cross-reference was updated. Other execution rulings that change
behaviour: seeding fails fast and is idempotent by name; HSTS belongs to Caddy; the Core case guard reads
the index, not the provider, with the adapter refusal as the backstop; and `/metrics` is hidden at Caddy by
default.

**Gap.** The environment M11 was built in has no provider account and no VPS, and the repository has no
remote. These stay unrun and are recorded, not faked, exactly as in M7 and M10:

- the S3/R2 live contract suite (`PSPS_LIVE_S3_CONFIG`);
- the Drive live contract suite and the 2 GiB restart-resume (`PSPS_LIVE_GDRIVE_CONFIG`; the latter is
  `Psps.Server.Tests --filter-trait Category=Live`);
- the OneDrive live contract suite (`PSPS_LIVE_ONEDRIVE_CONFIG`);
- the Dropbox live contract suite (`PSPS_LIVE_DROPBOX_CONFIG`);
- the manual mixed-deployment runbook and throughput table (`docs/providers/README.md`), and the manual
  `rclone mount`/`s3cmd` checks;
- the `deploy/README.md` VPS walk: its "Timing" table holds targets only, so the headline "under 15
  minutes" criterion is unmeasured;
- every GitHub Actions workflow (`ci.yml` including `security`, `compose-smoke` and dependency review;
  `release.yml`; `live.yml`). Their steps were replayed locally where possible and checked with actionlint,
  but none has run on GitHub. The osx-arm64 binary has never been built.

`docs/RELEASE.md` says each of these must run before a real tag. Its first log row records this run. The M7
gap is unchanged: `psps index restore` is implemented for `localfs` and `s3` only.

**Final-review fix wave** (M11.12, `ce71809`). The whole-branch review returned "Ready with fixes", and
one commit closed them. The folder lease is skipped for an adapter advertising the new
`AdapterCapabilities.AtomicEmptyFolderDelete`, which only S3 sets, so an S3 delete no longer waits behind
writes in its bucket or holds them back; LocalFs keeps the lease, S3 sessions persist their state unwrapped
and still resume an earlier envelope, the root is never a lease key, and a timed-out wait logs at Debug
(ADR-0024 decision 6, DS §5.1/§5.2). An out-of-range `x-amz-copy-source-range` answers `400 InvalidArgument`
(R15), and FS §14.3 states the `versionId` refusal for `CopyObject` too, now with a fact. The README quick
start talks to the dev profile on `http://localhost:8080`, and a macOS quarantine note was added. Only
`psps-dev` carries `build:`, so a failed prod pull from the bundle reports the pull error (ADR-0027); the
runbook drops its Dockerfile row and adds `chmod 600 .env`. The CI Semgrep image is pinned to 1.160.0 with
`--metrics=off`. ADR-0026 and DS §9.1 say the retired-adapter guard narrows the reauth race and name the
window. `docs/s3-api.md` notes rclone's `--timeout` for long copied parts, `RELEASE.md` adds an anonymous
GHCR pull, and `MultipartHandlers` binds its size error once. The items below are what the review left.

**Carries after M11 / post-v1** (closed in M12 except the items listed there as out of scope). The final
whole-branch review triaged these minors; what it fixed is in the paragraph above.

- **Post-v1 features:** the Box adapter (DS §7.7), and folder shares (FS §10 shares one file; DS §15).
- **Refresh-token write-back:** the write-back should compare-and-swap on the `updated_at` the adapter was
  built from, which would also close the PATCH roll-back race and the reauth window the retired-adapter guard
  only narrows (ADR-0026 point 4). The real OneDrive/Dropbox factory `PersistSecret` wiring is untested,
  and there are two duplicated `RotationWriteBack` helpers. `DropboxAdapterFactory.ConfigSchema` hard-codes
  `appKey`/`appSecret` instead of using `OAuthClientFields.For("dropbox")`. There is a wrong comment at
  `PartitionRepository.cs:148`. The delete-race fact checks only rendered messages. The identifier rule is
  duplicated in `InMemoryIndex`.
- **Case guard:** a dedup reference copy is refused (safe, but ADR-0025's rationale is wrong).
  `OccupiesPartitionAsync` assumes the node name equals the provider name (false positives only). The guard
  walks every ancestor × partition. `IsCaseSensitiveAsync` logs an adapter-build failure at Debug. The
  OneDrive and Dropbox `EnsureExactSpelling` are written differently. Drive `StatAsync` lacks the
  exact-over-older preference, so Drive duplicates can give a false `409`. `NfcTests` relies on a decomposed
  literal and `Nfc.Of`'s doc overclaims. `StorageConflictException` → `409` hard-codes `retryable:false`,
  though a OneDrive `423` lock is often transient. Trash restore-to-path and rescan/migrate are guarded only
  by the adapter backstop.
- **Folder lease:** the between-request gap of a multi-request upload (one in-flight upload may fail at
  completion; live content is never lost) should be stated in ADR-0024/DS §5.2, and closing it needs callers
  to consult the `uploads` table. There is no `SessionState` envelope test with a JSON adapter state. The fast path grants a lease with an
  already-cancelled token.
- **OneDrive/Dropbox HTTP:** `TimedGate` `Arm`/`Dispose` is unsynchronised, and `Arm` in `finally` arms on a
  failed serialisation. Some facts wait on real 200–300 ms delays rather than fake time. Slow-body facts
  cover fragment/append only, and the upload-session paths lack end-to-end bounded-body facts.
  `TimedGate.Armed` and `OneDriveUploadSession.Send` do not take `CancellationToken` last. There are stale
  comments (`SendWithResponseWaitAsync`, `UploadSession.Send`, `SendAsync`, a DS §7.4 double colon). The
  drive-probe error cap is the default. `Directory.Packages.props` has whitespace nits.
- **Deploy:** the `pgsty/*` images are pinned by tag, not digest, and are not named in the runbook's dev
  section. FS §18 should say seeds
  are for dev or throwaway credentials (`docker inspect` shows the environment). The dev profile sends HSTS
  on `localhost`. The dev seed interpolates the MinIO credentials into JSON unescaped. `psps.excalidraw` is
  named in `Dockerfile.dockerignore`. `TRUSTEDPROXIES__1` is inert with the
  `0.0.0.0` listener, but the Compose comment reads as if it acts today. `compose-smoke` with `enable_ipv6`
  on `ubuntu-latest` is unverified.
- **Metrics:** `MeteredAdapter.OutcomeOf` counts every `OperationCanceledException` as a caller cancel, so a
  provider timeout surfacing as a cancellation drops out. `MetricsAccessHandler` re-implements the scope
  check. `StateGaugesCollector` uses `TimeProvider`, not `IClock`. There is no HEAD-counts-0-bytes fact, and
  gauge single-flight is untested. A `ListAsync` consumer exception is recorded as `ok`. A renamed or removed
  partition keeps its counter series until restart. A part can be counted twice in the part-buffer gauge for
  a moment.
- **Hardening:** Semgrep only partly parses primary constructors (worth a note in `docs/SECURITY.md`).
  `An_s3_add_refused_by_the_health_check_logs_no_secret`
  lacks an empty-log guard. A Compose IPv6 comment is stale.
- **Release:** the `v*` tag trigger is too broad. The release gate omits the `security` job and an image
  smoke run. The Release fact ignores the publish exit code. A csproj comment says single-file applies to the
  Docker image. Referenced projects' pdbs are not embedded. The README has libicu and latest-URL gaps. Actions are pinned by tag, not SHA. The deploy tarball has no top-level folder. The owner step and
  `matrix.rid` are still interpolated into `run:` (not attacker-controlled).
- **Docs:** the OpenAPI `SortedSet` tag order would collapse two tags with the same name (cannot occur
  today). A `PSPS_UPDATE_OPENAPI=1` regenerate on Windows writes CRLF (Git normalises it; the diff is empty).
- **UploadPartCopy:** `DownloadService.OpenAsync`'s "re-check" re-reads nothing, so a source purged while
  the part waits on the upload lock answers a provider NotFound, not `NoSuchKey`. The Core XML doc
  overclaims. There are no zero-byte-source or
  mid-copy-failure retry facts. A missing source bucket answers `NoSuchKey`, for parity with `CopyObject`.
- **Live-only open questions:** the M10 list, still unanswered. Does Graph answer `nameAlreadyExists` to a
  `conflictBehavior: fail` move and copy? Does it accept a case-only rename, and does `move_v2`? Does a `503`
  always carry `Retry-After`? What is the `parentReference` shape on an explicit SharePoint `driveId`? Does
  a `fileSystemInfo.lastModifiedDateTime` PATCH stick on SharePoint (carry item 8)? Plus zero-byte OneDrive
  session completion, the `202` `nextExpectedRanges` start check, and the Dropbox 320 MiB round trip. New
  in M11: whether the rotated-token write-back holds across a real Entra rotation and restart; whether
  Drive's `name = '…'` query matches case-insensitively (DS §7.3); whether the loopback redirect URIs match
  real Entra and Dropbox registrations; whether a real IPv6 client address reaches ps-ps through Caddy on a
  Linux Docker Engine 27+ host; and the `macos-14` runner's architecture for the osx-arm64 binary.

## M12 — Post-v1 carries

Steps (the 57 numbered carries are in `docs/superpowers/plans/2026-10-02-m12-post-v1-carries.md`):
1. The refresh-token write-back compares `updated_at`; `PATCH` stops writing `config_json`; one write-back
   helper (carries 1–7).
2. Case guard follow-ups: one walk, restore and migration guarded, a provider lock is retryable, Drive
   exact-spelling stat, NFC facts (carries 8–16).
3. Folder lease: the empty-folder delete consults open uploads; a cancelled token acquires no lease
   (carries 17–19).
4. OneDrive and Dropbox HTTP: a race-free `TimedGate`, fake-time facts, bounded-body facts, stale comments
   (carries 20–26).
5. Metrics corrections (carries 27–33).
6. `UploadPartCopy`: a copy source is re-read before it is opened; a missing source bucket is `NoSuchBucket`
   (carries 34–37).
7. Deploy and hardening (carries 38–46).
8. Release pipeline and the published OpenAPI document (carries 47–57).

Acceptance: every in-scope carry closed with a fact or a recorded ruling; gate, Conformance, Perf and Release
green.

**Done, with the M11 gaps unchanged** (see **Gap** below). The Acceptance table in the plan above gives the
evidence, criterion by criterion. The work runs from `6463860` (after the plan commit `513eba8`) to this
record's commit, all on `main`, and every task review ended clean. Three tasks were added by controller
ruling while the milestone ran (6b, 6c and 6d below), because they fixed real defects found on the way. The
final whole-branch review returned "Ready with fixes"; one fix wave (M12.10) closed its findings, and its
re-review found the race that became Task 6d. A fourth added task, 6e, came from this record's own first
acceptance run: the Perf run failed, so the record waited for the fix. Evidence, task by task:

1. **Write-back CAS** (Task 1, `6463860`, ADR-0030). `UpdateConfigFieldAsync` writes only when
   `updated_at` still equals the value the adapter was built from, so the database refuses a superseded
   adapter's rotation. `PATCH` no longer writes `config_json`, and reauth writes it through its own
   `ReplaceConfigAsync`. One `PartitionConfig.WriteBackOf` replaces the three copies of the write-back lambda.
   A refused write is one Warning, "superseded", with no token in any log.
2. **Case guard** (Task 2, `1ce0abb`/`1128c7e`, ADR-0031). `CaseGuard` is extracted from `NamespaceService`.
   It skips case-sensitive partitions and walks the target once. Trash restore and blob migration are now
   guarded. A provider `423 Locked` answers `409` with `retryable: true`. Drive's stat prefers the exact
   spelling. OneDrive and Dropbox share one `EnsureFolderAsync` shape.
3. **Folder lease** (Task 3, `725d43f`/`f47fec3`, ADR-0032). `LeasedAdapter.DeleteFolderIfEmptyAsync` asks
   `IOpenUploads` under the exclusive lease, so a folder with an open upload in it is never deleted between
   two requests. The `uploads` row is now written before the session is released. The fix round also made
   every SQLite prefix match count characters, not UTF-16 units (uploads probe, node subtree queries and
   rewrite, trash filter), so a folder named outside the BMP no longer escapes them.
4. **OneDrive and Dropbox HTTP** (Task 4, `295283d`, no ADR). Both `TimedGate` copies arm and dispose under
   one lock, and the response wait starts only after a body is fully sent. Every real-delay fact now runs on
   `FakeTimeProvider`. New facts cover slow bodies and 10 MiB error bodies end to end.
5. **Metrics** (Task 5, `5730ad7`, ADR-0033). A cancellation the caller did not ask for counts as
   `unavailable`. `/metrics` and the scope policies share `ScopeRequirement.IsSatisfiedBy`. The gauge
   collector uses `IClock`, removes a gone partition's counter series at its next refresh, and reads the
   part buffer under the same gate that records a part.
6. **`UploadPartCopy`** (Task 6, `ee48637`/`ae2d0e0`, ADR-0034). `DownloadService.OpenAsync(NodeInfo, …)`
   re-reads the node, blob and partition before it opens anything, so a source purged while the part waits
   answers `404 NoSuchKey` naming the source and reads nothing. A missing source bucket is `NoSuchBucket`
   on both copy operations.
   - **6b** (`de7df36`/`e8c15de`, no ADR). Task 6's conformance runs failed about half the time on
     `aws s3 rb --force`. The cause was a `TrashService` race: deleting a dedup holder and its reference at
     once could leave a deleted file live. `BlobLocks` now serialises trash, reference removal (purge,
     `permanent: true`), restore and dedup `AddReference` per blob (DS §8.3).
   - **6c** (`8e2e4e8`, ADR-0035). Two defects 6b found. The index dropped `Cache=Shared`, which turned
     ordinary concurrency into `database is locked` 500s; a write still busy after 5 s now answers `503`
     (`IndexBusy` on REST, `SlowDown` on S3) and is safe to retry. S3 upload ids now start with a letter or
     digit, because about one in 64 started with `-`, which the aws CLI reads as an option.
   - **6d** (`f7decb6`, no ADR). The fix wave's re-review found that a single-file move wrote the blob row
     from a stale read outside the blob lock, so it could undo a migration's commit. `MoveFileAsync` now
     takes the blob lock and writes only its own columns, and a migration whose holder moved during the
     transfer is superseded. Ten facts run it on path-addressed and id-addressed fakes.
   - **6e** (`e312bf4`, ADR-0036). The first acceptance run for this record, at `f7decb6`, failed
     `Category=Perf` twice: the 50-round `S3ConcurrentDeleteLockTests` fact saw a fast `503 SlowDown` on a
     READ (SQLite error 5 while a pooled connection was being returned), which ADR-0035 and FS §15 say
     cannot happen. The cause is a race inside Microsoft.Data.Sqlite 10.0.11's pool. `Activate` runs outside
     the pool lock, and a connection caught halfway through it can be reclaimed as "leaked", so one SQLite
     handle could be handed to two connections at once. `IndexSqliteConnection` now opens index connections
     one at a time under a process-wide lock, and every index open goes through it. Turning pooling off
     was measured and rejected (3 000 sequential reads took 13.2–13.6 s instead of 0.4–1.0 s). The new
     `ConnectionPoolTests` fact is probabilistic, because the window is inside the library; it failed
     10/10 alone without the lock. The review decompiled the library and confirmed the cause.
7. **Deploy and hardening** (Task 7, `a20f189`, no ADR). `Dockerfile.dockerignore` is an allowlist. The dev
   MinIO images are pinned by digest and named in the runbook. Caddy sends no HSTS on loopback names.
   FS §18 says seeds are for dev or throwaway credentials.
8. **Release and OpenAPI** (Task 8, `9796d6f`, no ADR). `release.yml` runs only on SemVer tags, is gated by
   the reusable `security.yml`, and smoke-runs the image before it pushes. Every action is pinned by SHA.
   Single-file publishes embed every pdb. Two OpenAPI tags with one name fail loudly, and a regenerate on
   Windows writes LF. `actionlint` found 0 errors in 4 files. None of these workflows has run on GitHub.

**Final-review fix wave** (M12.10, `1d0ba1b`, no ADR; amendment notes in ADR-0027, ADR-0029, ADR-0033 and
ADR-0035). The migration commit now runs under the blob lock, so it cannot resurrect a file trashed during
the transfer. The two S3 concurrency facts retry only `SlowDown`, never a `500`. The 50-server concurrency
fact moved to `Category=Perf`, with a 10-round version in the gate. The doc drift the review listed was
fixed (DS §8.3, §9.4, §13; "the write that timed out was not applied; retrying is safe"), `HasAdminScope`
goes through the shared scope check, and the collector removes stale series right after it reads the
partitions.

This task's own runs, at `e312bf4`: `dotnet build -warnaserror` with 0 warnings; the gate, 3852 total /
3688 passed / 0 failed / 164 skipped (the Live- and platform-gated skips; `Psps.Server.Tests` took 7 min
20 s); `Category=Perf` 4/4 (the 1 GiB transfer, the kill-and-resume, the 5 000-file delete through a
restart, and the 50-round concurrent-delete fact M12.10 moved there); `LargeTransferTests` alone, whose
whole test process peaked at 158.8 MiB (69.9 MiB before the server started, so 88.8 MiB of growth), under
DS §14's 300 MiB; `Category=Release` 2/2; and `Category=Conformance` 6/6 with `PSPS_REQUIRE_DOCKER=1`. The
Semgrep command from `security.yml` (`semgrep/semgrep:1.160.0`, `p/csharp` + `p/secrets`, `--error`,
`--metrics=off`) found 0 findings in 941 files, run on a clean `git archive` export so no untracked file
was scanned. The first run, at `f7decb6`, also gave `dotnet list package --vulnerable --include-transitive`
clean on all 16 projects and `actionlint` 1.7.12 with 0 errors in 4 files. Task 6e changed no package and
no workflow, so those two were not re-run. The gate's watch item
(`PartitionAddS3Tests`' environment-variable fact) did not fail in either gate run.

**Review Focus.** Points 1, 2, 3 and 5 are met as written, by the facts the plan names. Point 4 ("a drain
survives it … never fail the job") was resolved by ruling, not as written. A drain that meets a case
sibling on its target skips that blob per blob: nothing is copied for it and the other blobs still move.
But the drain then ENDS FAILED and names the blob in the job's `error`, because a drain pass that leaves
blobs behind has always failed and the partition must not be marked drained. The operator renames or
migrates the blob and requeues (ADR-0031 decision 4; `DrainJobTests.A_blob_whose_target_holds_a_case_sibling_is_skipped_and_copies_nothing`).
A rebalance counts the same blob in `skipped`.

**Carried in from M11, ticked** (the plan's numbered list; commits as above):

1. Write-back CAS on `updated_at`: **closed**, Task 1 (Review Focus 1,
   `RefreshTokenWriteBackTests.A_rotation_after_a_reauth_commit_is_refused_before_the_old_adapter_is_retired`;
   Review Focus 2, `PartitionRepositoryTests.UpdateAsync_from_a_stale_read_never_rolls_back_a_written_back_secret`).
2. Factory `PersistSecret` wiring: **closed**, Task 1 (`OneDriveFactoryWriteBackTests`,
   `DropboxFactoryWriteBackTests`).
3. Duplicated `RotationWriteBack`: **closed**, Task 1 (`PartitionConfig.WriteBackOf`).
4. Dropbox schema: **closed**, Task 1 (`OAuthClientFields.For`; `DropboxConfigTests`).
5. Wrong `PartitionRepository` comment: **closed**, Task 1.
6. Delete-race fact checks rendered messages only: **closed**, Task 1 (now every issued token against
   `Logs.TextSince`).
7. Duplicated identifier rule: **closed**, Task 1 (`ConfigFieldName`).
8. Reference-copy rationale: **closed**, Task 2. The comment at `NamespaceService.cs:294` now gives the real
   reason (promotion moves the object onto the reference's path), pinned by
   `CaseGuardTests.A_reference_copy_beside_a_case_sibling_is_refused_because_promotion_would_move_it_there`.
9. Node name vs provider name: **closed by ruling** (`CaseGuard.cs:19–26`: names are compared and a reference
   occupies its own path; both err toward a refusal), pinned by `A_dedup_reference_counts_as_occupying_its_own_path`.
10. Ancestor × partition walk: **closed**, Task 2 (`A_folder_move_over_three_partitions_lists_each_target_level_once`).
11. Adapter-build failure logged at Debug: **closed**, Task 2 (Warning naming the partition).
12. Two `EnsureExactSpelling` shapes: **closed**, Task 2 (one loop, one body, NFC on both sides).
13. Drive stat exact-over-older: **closed**, Task 2 (`GoogleDriveOperationsTests`).
14. `NfcTests` literal and `Nfc.Of` doc: **closed**, Task 2 (escapes only).
15. `423` retryable: **closed**, Task 2 (`CaseCollisionTests.A_provider_lock_answers_409_with_retryable_true`).
16. Restore and migration guarded: **closed**, Task 2. Rescan gets no guard by ruling
    (`docs/adr/0031-case-guard-covers-restore-and-migration.md:51`: what it imports already coexists on the
    provider).
17. Between-request gap: **closed**, Task 3 (Review Focus 3,
    `LeasedAdapterFolderLeaseTests.A_delete_between_two_requests_of_an_open_upload_leaves_the_folder`;
    `FolderGapTests`).
18. `SessionState` envelope with JSON state: **closed**, Task 3.
19. Lease granted on a cancelled token: **closed**, Task 3.
20. `TimedGate` races and arming on a failed send: **closed**, Task 4 (`TimedGateTests`, both copies).
21. Real-delay facts: **closed**, Task 4 (fake time).
22. Slow-body and bounded-body coverage: **closed**, Task 4.
23. `CancellationToken` last: **closed**, Task 4.
24. Stale comments and the DS §7.4 sentence: **closed**, Task 4.
25. Drive-probe error cap: **closed**, Task 4 (`The_drive_probe_reads_at_most_the_configured_error_cap`).
26. `Directory.Packages.props` nits: **closed**, Task 4.
27. Every `OperationCanceledException` uncounted: **closed**, Task 5 (`MeteredAdapterTests`).
28. Re-implemented scope check: **closed**, Task 5, and `HasAdminScope` in M12.10.
29. `TimeProvider` in the collector: **closed**, Task 5 (`IClock`).
30. HEAD bytes and single-flight facts: **closed**, Task 5.
31. Consumer exception counted `ok`: **closed by ruling** (`MeteredAdapter.cs:17` and ADR-0033: the
    provider answered every page it was asked for), pinned by `A_listing_abandoned_by_its_consumer_counts_ok_once`.
32. Series kept after rename or removal: **closed**, Task 5 (removed at the next refresh; order fixed in
    M12.10).
33. A part counted twice: **closed**, Task 5 (`PartBufferServiceTests.A_recorded_part_is_never_counted_twice`).
34. Re-check re-read nothing: **closed**, Task 6 (Review Focus 5,
    `UploadPartCopyTests.A_source_purged_while_the_part_waits_is_NoSuchKey_and_reads_nothing`).
35. Core XML doc: **closed**, Task 6.
36. Zero-byte and mid-copy retry facts: **closed**, Task 6.
37. Missing source bucket: **closed**, Task 6 (`NoSuchBucket` on `UploadPartCopy` and `CopyObject`).
38. Dev images by tag: **closed**, Task 7 (`tag@sha256` digests; runbook names them).
39. FS §18 seeds: **closed**, Task 7.
40. HSTS on `localhost`: **closed**, Task 7.
41. Seed credentials unescaped: **closed as documented**, Task 7 (the comment and runbook say the
    credentials must not contain `"` or `\`).
42. A user's untracked file named in `Dockerfile.dockerignore`: **closed**, Task 7 (an allowlist that names
    no file).
43. `TRUSTEDPROXIES__1` comment: **closed**, Task 7.
44. Semgrep and primary constructors: **closed**, Task 7 (`docs/SECURITY.md`).
45. Empty-log guard: **closed**, Task 7.
46. Stale IPv6 comment: **closed**, Task 7.
47. `v*` trigger: **closed**, Task 8 (SemVer patterns, plus a SemVer check before any side effect).
48. Release gate without `security` or image smoke: **closed**, Task 8.
49. Publish exit code ignored: **closed**, Task 8.
50. csproj single-file comment: **closed**, Task 8.
51. Referenced pdbs not embedded: **closed**, Task 8 (`VersionTests.A_single_file_publish_embeds_every_pdb`).
52. README libicu and latest URL: **closed**, Task 8.
53. Actions pinned by tag: **closed**, Task 8 (SHA pins with the tag in a comment).
54. Tarball without a top-level folder: **closed**, Task 8 (`psps-deploy-<version>/`).
55. `run:` interpolation: **closed**, Task 8 (through `env:`).
56. OpenAPI tag collapse: **closed**, Task 8 (fails loudly, by the plan's ruling).
57. CRLF regenerate: **closed**, Task 8 (`The_regenerated_document_uses_LF_only`).

**Out of scope, restated** (nothing in this environment can close them):
- **Box adapter** (DS §7.7): a post-v1 feature; it needs a live Box account and the user's decision to build it.
- **Folder shares** (FS §10 shares one file; DS §15): a new feature surface with its own spec work; the
  user's decision.
- **`compose-smoke` with `enable_ipv6` on `ubuntu-latest`**: only a GitHub-hosted run can verify it, and
  there is no remote.
- **Every live-only open question** (the M11 list above): each needs a real provider account, a Linux VPS
  or a GitHub run.

**Rulings of note.** ADR-0030 (the write-back compares `updated_at`), ADR-0031 (the case guard covers
restore and migration; a provider lock is retryable), ADR-0032 (the empty-folder delete consults open
uploads), ADR-0033 (a provider timeout counts `unavailable`; a gone partition's series are removed),
ADR-0034 (a copy source is re-read before it is opened), ADR-0035 (no shared cache; a busy write is a
retryable `503`; upload ids start with a letter or digit) and ADR-0036 (index connections open one at a
time; it amends ADR-0035). Tasks 4, 6b, 6d, 7 and 8 and the fix wave took none. Execution rulings in the ledger that change behaviour or scope: work lands on `main`; a drain with a
case conflict ends failed naming the blob, and tries only its first-choice target (no fallback); the
gap fact uses a Drive-shaped test factory, because plain LocalFs cannot show the gap; Task 3's fix round
also fixed the same character-count defect in the node queries; an unauthenticated identity on `/metrics` is
`401` and an authenticated one with a bad scope is `403`, like every other scope-gated route; Tasks 6b, 6c,
6d and 6e were added; and the final review ran before this task, so this record covers the fixed tree. The DS
§10.2 copy-range doc fix landed before M12, as `2eaa167` (M11.12).

**Gap.** Unchanged from M11. The environment has no provider account and no VPS, and the repository has no
remote. So the S3/R2, Drive (with the 2 GiB restart-resume), OneDrive and Dropbox live suites, the manual
runbook and `rclone mount`/`s3cmd` checks, the `deploy/README.md` VPS walk, and every GitHub Actions
workflow (`ci.yml`, `security.yml`, `release.yml`, `live.yml`) are still unrun. Workflow edits were checked
with `actionlint` and local replays only. `psps index restore` is still implemented for `localfs` and `s3`
only.

**Carries after M12 / post-v1.** The final whole-branch review triaged every deferred minor in the M12
ledger as a carry; these are the ones no later task closed. The 6d, 6e and fix-wave lines came after that
review, and their own reviews carried them.

- **Write-back:** the reauth-race fact does not assert the Warning says "superseded". `FormField` and
  `WithRotatingToken` are duplicated in the OneDrive and Dropbox factory write-back facts, with different
  token-request predicates. One edited line in `docs/providers/onedrive.md` is over-wide.
  `UpdateConfigFieldAsync`'s follow-up existence check is a separate read (a delete in between answers
  NotFound instead of `false`; harmless).
- **Case guard:** `BlobMigrator` guards only the holder's path, not live references' paths (the adapter
  refusal backstops). `IsCaseSensitiveAsync` runs twice per partition on a case-only folder rename. The
  reference-copy fact lacks a precondition that the copy really is a reference. `CaseGuard.ChildPageSize`
  duplicates `NamespaceService.SubtreePageSize`.
- **Folder lease:** in `UploadPreparer`, an empty-folder delete can still slip in between
  `EnsureFolderAsync(parent)` returning and `BeginUploadAsync` taking its lease (pre-existing).
  `LeasedAdapter` silently skips the probe when it gets `IOpenUploads` without a partition id. No
  `AdapterRegistry` fact checks that both reach the `LeasedAdapter`. `DeleteFolderIfEmptyBestEffortAsync`
  also catches `OperationCanceledException` (pre-existing, harmless).
- **OneDrive/Dropbox HTTP:** no fact runs `TimedGate.Fire()` on a disposed gate. `Fire()` swallows only
  `ObjectDisposedException`. `ScriptedHandler`'s two `Hang` overloads repeat the rule body. The
  `ResponseWaitContent` summary line is about 170 characters in both timing files.
- **Metrics:** the rename fact cannot catch a `MeteredAdapter` still built under the old name.
  `RecordBufferedAsync` throws on a null `record` before the promised release. `ScopePoliciesTests` boots a
  host for every theory row (about 0.4 s each). No fact covers a cancelled gate wait releasing its
  reservation.
- **`UploadPartCopy`:** a third copy of the "bucket exists" rule lives in `S3CopySource.MissingAsync`. A
  promotion between the blob re-read and `OpenReadAsync` can still move the object (a live source answers
  `NoSuchKey`). `FaultyAdapter.FailReadsAt` at or past the length throws instead of ending the stream.
- **Blob lock (6b, 6d):** no facts for a double delete, a changed blob id while waiting, or
  `RemoveReferenceAsync`'s node-gone and blob-changed branches. `AddReferenceAsync` sends a missing (not
  just trashed) holder down the reviving path, where the move then fails; a null old holder gives a
  misleading `PartitionUnavailableException`. The reviving path does not offer the emptied trash slot folder
  for deletion, and its transaction is covered by in-memory fakes only. `RestoreLockedAsync` does not
  re-check that the destination is still free under the lock. A `permanent: true` folder delete now fails
  on a file trashed concurrently (a requeue recovers). No fact covers the 404 when a moved file's source is
  moved or trashed while the move waits on the lock. A superseded drain or rebalance deletes its copy by
  path on path-addressed targets, so if a rename freed that path and a new upload landed there in between,
  the cleanup deletes the new live object (three-party race; compare object identity before the delete, or
  hold the destination path lock from the final move to the commit). `MoveLiveFileAsync`'s compensation
  also wraps the blob-row transaction, so a row-write failure after a good provider move resets the node
  path while the object sits at the new path (compensate only when the adapter move threw).
- **Index busy (6c, M12.10):** a busy `SlowDown` is logged at Error on S3 (`S3Router` logs every 5xx at
  Error) but at Warning on REST, while ADR-0035 says Warning. The upload-id length fact asserts `>= 32`;
  ids are exactly 33. The 4 s threshold in `S3ConcurrentDeleteLockTests` cannot catch a statement-level
  `SQLITE_LOCKED` regression (the Index `ConcurrencyTests` remain the guard), and its log assertion can
  flake if a background job's write waits out 5 s in a round with no timed-out delete.
- **Index connections (6e):** `IndexSqliteConnection`, ADR-0036 and DS §4 say the pool reclaims leaked
  connections only in `Open` (and `ClearPool`), but the library also reclaims from its prune timer and on
  process exit (out of reach in practice; the docs are incomplete). `ConnectionPoolTests` is probabilistic
  and always spends its 8 s; a deterministic guard that the DI context's connection is an
  `IndexSqliteConnection` would add a cheap check. Only doc comments stop a future plain `new
  SqliteConnection(…)` on the index from bypassing the lock.
- **Deploy:** `HEAD /healthz` answers `403` from the S3 layer while `GET` is `200` (pre-existing). The
  Caddyfile's `not host … ::1` may not match a bracketed `Host: [::1]`. `MinioFixture` pins its test image
  by tag only.
- **Release:** `VersionTests` uses `RuntimeInformation.RuntimeIdentifier`, which a distro-built .NET
  reports as, say, `ubuntu.24.04-x64` (local Release runs only). The image push step rebuilds from the
  builder cache rather than pushing the smoked image.
- **Live-only open questions:** the M11 list, unchanged.

---

## Milestone dependency graph

```
M0 → M1 → M2 → M3 → M4 → M5 → M6 → M7 → M8 → M9 → M10 → M11 → M12
                 └──────────────┐            ↑
                                └── (M4 can start in parallel with M3 if two agents work; M5 needs both)
```

## Definition of done (whole project)

- Every FS §20 scenario is covered by an automated test or an explicit manual procedure in docs.
- Contract suite passes on all five adapters (LocalFs, S3/MinIO in CI; Drive, OneDrive, Dropbox live).
- rclone and aws-cli conformance green.
- No warnings; no `TODO` without an issue reference; ADR log complete for every deviation from the specs.
