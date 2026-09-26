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

---

## Milestone dependency graph

```
M0 → M1 → M2 → M3 → M4 → M5 → M6 → M7 → M8 → M9 → M10 → M11
                 └──────────────┐            ↑
                                └── (M4 can start in parallel with M3 if two agents work; M5 needs both)
```

## Definition of done (whole project)

- Every FS §20 scenario is covered by an automated test or an explicit manual procedure in docs.
- Contract suite passes on all five adapters (LocalFs, S3/MinIO in CI; Drive, OneDrive, Dropbox live).
- rclone and aws-cli conformance green.
- No warnings; no `TODO` without an issue reference; ADR log complete for every deviation from the specs.
