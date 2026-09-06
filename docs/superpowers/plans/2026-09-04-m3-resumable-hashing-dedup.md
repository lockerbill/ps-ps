# M3 — Resumable uploads, hashing, dedup

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test` before every commit. Steps use checkbox syntax.

**Goal:** Resumable REST uploads that survive restarts (parts forwarded and hashed strictly in order, bounded disk buffer for out-of-order parts), a serialisable incremental SHA-256/MD5 in Core, composite ETags, `X-Psps-Sha256` verification on completion, same-content metadata-only overwrite, and reference-mode dedup with the holder/canonical rules — so FS §20 scenarios 4 and 6 pass.

**Architecture:** DS §6.2 (UploadSessionService, ordered forwarding, per-upload semaphore, re-hydration per request), §6.3 (PartBufferService), §6.1 steps 7–10 (same-content, dedup, commit), §8.3 (BlobService: FindLiveBlob, AddReference/RemoveReference, holder rule, promotion), §3.2 tables `uploads`, `upload_parts`; FS §6.2, §6.4, §8.1, §13 (`/v1/uploads*`, `POST /v1/files/link`), §17 (`cp` resumable, `sync`).

**Tech Stack:** unchanged. No new packages.

**Spec:** FS §3.3 (same-content), §6.2, §6.4, §8.1, §13, §17, §18 (`upload.*`, `dedup.mode`), §20 scenarios 4, 6; DS §3.2, §3.3, §6.1–6.3, §8.3, §14; IP M3; ADR-0013, ADR-0014.

## Global Constraints

- Same as M1/M2 (pure Core, streaming, ordinal, counters never via `UpdateAsync`, no transaction across adapter calls, FK-safe order, warnings-as-errors, no `TODO`).
- **Parts are forwarded to the provider and fed to the hash strictly in order** (ADR-0014). Never compute a blob's SHA-256 any other way (CLAUDE.md).
- The only disk buffer is `<dataDir>/partbuf/` bounded by `upload.partBufferBytes`.
- Trash does not exist yet (M6): overwrite still deletes the old object after the new one is in place (M1 rule). Dedup ↔ trash cases arrive in M6.
- Commit messages `M3.<step>: <what>` with the session trailers.

## Existing code you build on (exact names)

- `Psps.Core.Abstractions.Storage.IUploadSession` (`WritePartAsync(int partNumber, Stream content, long length, ct)`, `CompleteAsync(CompleteOptions)`, `AbortAsync`, `Serialize()`, `BytesAccepted`, `NextPartNumber`), `IStorageAdapter.BeginUploadAsync/ResumeUploadAsync`, `PutOptions(ContentType, Mtime, UserMeta, ExpectedSha256)`, `PutResult(..., ProviderHashKind)`.
- `Psps.Adapters.LocalFs.LocalFsUploadSession` (append-to-file; `CompleteAsync` re-reads for MD5 — to be replaced by the incremental state).
- `Psps.Core.Services.UploadService` (`PrepareFirstUsableAsync`/`PrepareAsync`/`Prepared` with reservation; `StreamAndCommitAsync`; `TempObjectCleanup`), `PlacementService`, `ReservationService` (`ownerKind` `request|upload`), `NamespaceService` (`EnsureFolderAsync`, purge helpers), `DownloadService`.
- `Psps.Core.Domain.{Blob (HolderNodeId, RefCount, IsCanonical on Node), Node}`, `IBlobRepository.FindLiveAsync(sha256, size)`, `GetByIdsAsync`, `StreamByPartitionAsync`; `INodeRepository`.
- `Psps.Core.Streams.{HashingStream, LengthEnforcingStream, LengthCheckedReadStream}`.
- `Psps.Core.Options.PspsOptions.Upload { PartSize, SingleShotMaxBytes, PartBufferBytes, SessionTtl }`, `Dedup.Mode`, `IPspsSettings.Current`.
- Server: `FilesEndpoints`, `Dto`, `PspsExceptionHandler`, `RequestSizeLimit` metadata pattern; Client `PspsClient`; CLI `CpCommand`, `CliEnvironment`.
- Tests: `PspsFactory` (+`RestartAsync`, `RegisterFaultyLocalFs`), `FaultyAdapter`, `InMemoryIndex`/`InMemoryAdapter` fakes, `StorageAdapterContractTests`.

## Shared contracts (every task must match these exactly)

### Incremental hashing (DS §6.2, `Psps.Core.Hashing`)

```csharp
namespace Psps.Core.Hashing;
public sealed class IncrementalSha256 { public void Append(ReadOnlySpan<byte> data); public byte[] Export(); /* ≤ 112 bytes: 8 h-words + bit length + pending block */ public static IncrementalSha256 Import(ReadOnlySpan<byte> state); public byte[] Finish(); /* 32 bytes; instance unusable afterwards */ public IncrementalSha256 Clone(); }
public sealed class IncrementalMd5    { same shape; state ≤ 88 bytes }
public sealed class HashState          // what uploads.hash_state stores
{ public IncrementalSha256 Sha256; public IncrementalMd5 Md5; public long Bytes; public byte[] Export(); /* versioned: 0x01 + lengths + payloads, ≤ 256 bytes */ public static HashState Import(ReadOnlySpan<byte>); public static HashState New(); }
public sealed class HashStateStream(Stream inner, HashState state) : Stream   // read-through; advances the state as bytes are read (no finalisation)
public static class CompositeETag { public static string Compute(IReadOnlyList<byte[]> partMd5s); /* "<md5hex-of-concat>-<n>" */ }
```
Both algorithms are hand-written (RFC 6234 / RFC 1321) and tested against `System.Security.Cryptography` on random inputs, block boundaries (55/56/63/64/65 bytes), empty input, and export/import mid-block.

### Index (DS §3.2 `uploads`, `upload_parts`)

```csharp
namespace Psps.Core.Domain;
public sealed class Upload { Id (u_), Kind ("rest"|"s3"), Path, PartitionId, DeclaredSize (long?), ExpectedSha256?, ContentType?, Mtime?, UserMetaJson?, PartSize, NextPart (int, starts 1), BytesReceived, HashState (byte[]), ProviderSessionJson, Overwrite (bool), ApiKeyId, S3UploadId?, TempPath (provider path of the temp object — add: DS lists it implicitly via provider_session_json; store explicitly), ReservationId?, CreatedAt, LastActivityAt, ExpiresAt }
public sealed class UploadPart { UploadId, PartNumber, Size, Md5 (hex), Status ("buffered"|"forwarded"), BufferFile? }
public interface IUploadRepository { GetByIdAsync; AddAsync; UpdateAsync; DeleteAsync; Task<IReadOnlyList<Upload>> ListByApiKeyAsync(apiKeyId, ct); Task<IReadOnlyList<Upload>> ListExpiredAsync(DateTimeOffset now, ct); Task<IReadOnlyList<UploadPart>> GetPartsAsync(uploadId, ct); Task UpsertPartAsync(UploadPart, ct); Task<long> SumBufferedBytesAsync(ct); Task<Upload?> GetByS3UploadIdAsync(string, ct); }
```
Migration `M3Uploads`: tables `uploads` (PK id, FK partition_id RESTRICT, index `(expires_at)`, `(api_key_id)`, unique `(s3_upload_id)` where not null) and `upload_parts` (PK `(upload_id, part_number)`, FK upload_id CASCADE, index `(status)`). Reservations of `owner_kind = upload` carry `owner_id = upload id`; `ReservationService.ReconcileAtStartupAsync` now drops `upload` reservations only when no `uploads` row exists (join), still drops all `request` ones.

### UploadSessionService (DS §6.2) — REST-facing API

```csharp
namespace Psps.Core.Services;
public sealed record BeginUploadRequest(VirtualPath Path, long? Size, string? ExpectedSha256, string? ContentType, DateTimeOffset? Mtime, string? PartitionOverride, bool Overwrite, string ApiKeyId, string Kind /* "rest" */);
public sealed record UploadStatus(string UploadId, int NextPart, long BytesReceived, long PartSize, DateTimeOffset ExpiresAt, long? DeclaredSize, VirtualPath Path);
public sealed record PartOutcome(int PartNumber, bool Buffered, int NextPart, long BytesReceived);
public sealed class UploadSessionService(...)
{
    Task<UploadStatus> BeginAsync(BeginUploadRequest req, ct);           // placement + prepare (reservation ownerKind "upload" when size known) + adapter.BeginUploadAsync(tempPath, size) + persist row with HashState.New()
    Task<PartOutcome>  WritePartAsync(string uploadId, int partNumber, Stream content, long length, ct);
    Task<UploadStatus> GetAsync(string uploadId, ct);
    Task<PutOutcome>   CompleteAsync(string uploadId, string? sha256, ct);
    Task               AbortAsync(string uploadId, ct);
    Task<IReadOnlyList<UploadStatus>> ListForKeyAsync(string apiKeyId, ct);
    Task<int>          CleanupExpiredAsync(ct);                            // called by the M3 hosted cleanup loop (M6 turns it into the upload-cleanup job)
}
```
Semantics (binding):
- Per-upload serialisation: `ConcurrentDictionary<string, SemaphoreSlim>` in a singleton `UploadLocks` (Core) — `WritePartAsync`/`CompleteAsync`/`AbortAsync` hold it. State re-hydrated from `uploads` on every call (no in-memory session): `adapter.ResumeUploadAsync(ProviderSessionJson)`, `HashState.Import(hash_state)`.
- `WritePartAsync(n)`: `n < 1` or (`DeclaredSize` known and `n` beyond the last part) → `ValidationException`; every part except the last must be exactly `PartSize` (`ValidationException("part size")`); `n == NextPart` → forward through `HashStateStream` + a per-part MD5 stream → `session.WritePartAsync` → then in ONE transaction: upsert part `forwarded`, `NextPart++`, `BytesReceived += len`, `hash_state = state.Export()`, `provider_session_json = session.Serialize()`, `LastActivityAt`; then drain: while a `buffered` part `NextPart` exists → forward it from the buffer file the same way and delete the file. `n > NextPart`: if `PartBufferService.TryReserve(len)` → write to `<dataDir>/partbuf/<uploadId>/<n>` computing MD5, upsert part `buffered` with `BufferFile`; else `PartOutOfOrderException(nextPart)` (new Core error, code `PartOutOfOrder`, HTTP 409, details `{ nextPart }`). `n < NextPart` (already received): compare size+MD5 with the stored part → equal → idempotent `PartOutcome` (200), different → `InvalidPartException` (400 `InvalidPart`).
- `CompleteAsync`: all parts 1..N forwarded (N = `NextPart − 1`; when `DeclaredSize` known, `BytesReceived == DeclaredSize` else `ValidationException("incomplete")`) → `session.CompleteAsync` → `HashState` finish → sha/md5 hex → verify against `ExpectedSha256 ?? sha256 argument` (mismatch → delete temp, release reservation, delete row, `ChecksumMismatchException`) → composite ETag when parts > 1 (`CompositeETag.Compute(part md5s in order)`) else `"<md5>"` → then exactly DS §6.1 steps 7–10 via the shared `UploadCommitter` (see below) → delete `uploads` row + part files. Zero-part complete → `ValidationException`.
- `AbortAsync`: `session.AbortAsync`, delete temp object (best effort), delete buffer files, release reservation, delete row. Idempotent for unknown ids? → `NotFoundException`.
- Expiry: `ExpiresAt = LastActivityAt + upload.sessionTtl`, refreshed on every part; `GetAsync` of an expired upload → `UploadExpiredException` (410 `UploadExpired`); `CleanupExpiredAsync` aborts expired sessions (same as AbortAsync). A hosted `UploadCleanupService` (Server) runs it every 10 minutes and once at startup (DS §4.1) — M6 replaces it with the job.

### PartBufferService (DS §6.3)

```csharp
public sealed class PartBufferService(string dataDir, IPspsSettings settings, IUploadRepository uploads)
{ public string Root { get; } /* <dataDir>/partbuf */ public Task<bool> TryReserveAsync(long bytes, ct); /* Σ buffered (from upload_parts) + inflight ≤ upload.partBufferBytes */ public void Release(long bytes); public string PathFor(uploadId, partNumber); public Task DeleteUploadFilesAsync(uploadId, ct); public Task CleanOrphansAsync(ct); /* files whose upload row is gone */ }
```
Budget accounting: persisted truth = `SumBufferedBytesAsync`; an in-memory `inflight` counter covers parts being written; `partBufferBytes = 0` → never buffer.

### UploadCommitter — DS §6.1 steps 7–10 shared by single-shot and resumable

```csharp
public sealed record CommitInput(VirtualPath Path, Partition Partition, IStorageAdapter Adapter, ProviderPath TempPath, PutResult TempResult, string Sha256, string Md5, long Size, string ETag, string? ContentType, DateTimeOffset? Mtime, IReadOnlyDictionary<string,string>? UserMeta, Reservation? Reservation, bool FailIfExists);
public sealed class UploadCommitter(...) { Task<PutOutcome> CommitAsync(CommitInput input, ct); }
```
Steps: (7) live node at path references a blob with the same `(sha256, size)` → delete temp, release, update node metadata only (mtime/contentType/userMeta), return `PutOutcome(Created:false)`; (8) overwrite of a different live node → M1 rule (delete old after commit; M6: trash); (9) `dedup.mode == reference` (from `IPspsSettings`) and `blobs.FindLiveAsync(sha256, size)` exists whose partition is Active or ReadOnly → delete temp, release, create the node as a reference (`IsCanonical=false`, `BlobId`, `RefCount++` via `BlobService.AddReferenceAsync`) — the reservation on the upload partition is released and its `used_bytes` untouched; (10) otherwise `MoveAsync(temp → final)` + transaction: blob (holder = new node, RefCount 1) + node (`IsCanonical=true`) + used bytes + release. `UploadService.PutAsync` is refactored to use the committer (single-shot: ETag `"<md5>"`, `ProviderHashKind` from the adapter). The M2 final review notes the prepare/commit seams are currently private and fused inside `StreamAndCommitAsync` (~220 lines): Task 4 extracts `UploadCommitter` (steps 7–10) and a shared `UploadPreparer` (the candidate loop) with a **no-reservation variant** for unknown-size resumable uploads (FS §5.5: first candidate, no reservation).

### BlobService / dedup (DS §8.3) — M3 scope

```csharp
public sealed class BlobService(INodeRepository, IBlobRepository, IPartitionRepository, IAdapterRegistry, IUnitOfWork, IClock, ILogger)
{
    Task<Blob?> FindLiveAsync(string sha256, long size, ct);                       // active|readonly partitions only
    Task<Node>  AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, ct);  // node with IsCanonical=false; RefCount++ (single UPDATE blobs SET ref_count = ref_count + 1)
    Task        RemoveReferenceAsync(Blob blob, Node node, ct);                     // M3: live nodes only. RefCount--; if node was canonical and live references remain → promote: pick the live reference with the smallest path (ordinal); adapter.MoveAsync(object → new canonical's provider path); blob.ProviderRef/HolderNodeId update; new node IsCanonical=true — all with the move OUTSIDE the transaction and index compensation on failure (like MoveFileAsync); if it was the last reference → adapter.DeleteAsync + delete blob + used_bytes −= size.
}
```
`NamespaceService.DeleteAsync` (file) and `MoveAsync`/`CopyAsync` become dedup-aware: delete → `RemoveReferenceAsync`; copy with dedup on → `AddReferenceAsync` (no provider copy; FS §3.3); move of a reference node → index-only (nothing to move); move of the canonical node → moves the object (existing behaviour). `POST /v1/files/link { path, sha256, size }` → `FindLiveAsync` → `AddReferenceAsync` (404 `BlobNotFound` when none). `stat`/Node JSON already carry `canonical`/`refCount`.

### REST (FS §6.2, §13)

- `POST /v1/uploads` (rw) `{ path, size?, sha256?, contentType?, mtime?, partition?, overwrite? }` → 201 `{ uploadId, partSize, nextPart: 1, expiresAt }`.
- `PUT /v1/uploads/{id}/parts/{n}` (rw): `Content-Length` required (411); → 200 `{ partNumber, nextPart, bytesReceived, buffered }`; 409 `PartOutOfOrder` `{ details: { nextPart } }`; 400 `InvalidPart`; 410 `UploadExpired`; 404.
- `GET /v1/uploads/{id}` → `{ uploadId, path, nextPart, bytesReceived, partSize, expiresAt, declaredSize }`; `GET /v1/uploads` → the caller's key's uploads.
- `POST /v1/uploads/{id}/complete` `{ sha256? }` → 201/200 Node JSON (+ `ETag`, `X-Psps-Sha256`, `X-Psps-Partition`); 422 `ChecksumMismatch`; 409 `PartOutOfOrder` when parts missing.
- `DELETE /v1/uploads/{id}` → 204.
- `POST /v1/files/link` (rw) → 201 Node JSON / 404 `BlobNotFound`.
- Uploads are owned by the API key that began them; another key → 404 (admin sees all in `GET /v1/uploads?all=true`).
- `X-Psps-Sha256` on `PUT /v1/files/content` unchanged; `PutOptions.ExpectedSha256` forwarded (M1.9).

### Client + CLI (FS §17, DS §11)

- Client: `BeginUploadAsync`, `UploadPartAsync(id, n, Stream, long)`, `GetUploadAsync`, `CompleteUploadAsync(id, sha?)`, `AbortUploadAsync`, `ListUploadsAsync`, `LinkAsync(path, sha256, size)`.
- CLI `cp`: local→remote files larger than `upload.singleShotMaxBytes` (client-side threshold from `--single-shot-max` option, default 256 MiB; the server's setting is not queried) use resumable: compute nothing up front unless `--sha256`; begin → parts in order → complete. Resume state in `<cache dir>/psps/uploads.json` (`%LOCALAPPDATA%\psps` on Windows, `$XDG_CACHE_HOME`/`~/.cache/psps` elsewhere): entries `{ localPath, size, mtime, remotePath, server, uploadId, partSize }`; on start, if an entry matches (same local file size+mtime, remote path, server) → `GET /v1/uploads/{id}` → continue from `nextPart` (seek the local file); entry removed on complete/abort/404. Progress line unchanged. `--sha256` sends the hash at begin and verifies on complete.
- CLI `sync <src> <dst> [--delete] [--dry-run]`: one-way local→remote and remote→local; compare by size + mtime (second precision) first; when both match → skip; when size matches but mtime differs → hash locally (streaming) and compare to the remote `sha256` (stat); different → transfer (via `cp` logic); before uploading a file whose hash is known, try `POST /v1/files/link` first (dedup shortcut; 404 → normal upload); `--delete` removes destination entries absent at the source (remote delete = trash later; M3 = permanent delete with a warning line); `--dry-run` prints the plan. Output: one line per action (`upload`, `download`, `link`, `skip`, `delete`) and a summary.

---

## Task 1: Incremental SHA-256/MD5 with exportable state, HashState, composite ETag

**Files:** `src/Psps.Core/Hashing/{IncrementalSha256,IncrementalMd5,HashState,HashStateStream,CompositeETag}.cs`; tests `tests/Psps.Core.Tests/Hashing/*`.
- [ ] Tests vs `SHA256.HashData`/`MD5.HashData` (random lengths 0..1000, 1 MiB, block boundaries, appends of 1 byte, export/import at every offset of a 200-byte input, clone independence); `HashState` round trip size ≤ 256; composite ETag vector (`aws` known example: two parts → `<md5>-2`).
- [ ] Implement (constant tables, unrolled or loop compression; no unsafe needed); gate; commit `M3.1: incremental SHA-256/MD5 with exportable state, HashState, composite ETag`.

## Task 2: Index — uploads/upload_parts tables, IUploadRepository, reconciliation join

**Files:** domain + interface in Core, `src/Psps.Index/{Configurations,Repositories,Migrations}`, fake `InMemoryIndex.M3.cs`; `ReservationService.ReconcileAtStartupAsync` update; tests in `Psps.Index.Tests`.
- [ ] Migration `M3Uploads`; repository tests (CRUD, parts upsert, expired listing, buffered sum, S3 id lookup); reconciliation keeps `upload` reservations with a live row and drops orphans.
- [ ] Gate; commit `M3.2: index — uploads and upload_parts tables, IUploadRepository, reservation reconciliation by upload row`.

## Task 3: LocalFs resumable session with incremental state + contract tests

**Files:** `src/Psps.Adapters.LocalFs/LocalFsUploadSession.cs`, contract tests (`begin → write parts → Serialize → new adapter instance → Resume → write → Complete` yields correct MD5/size; abort deletes; resume with mismatched `bytes` vs file length → `StorageException`); `FaultyAdapter` wraps sessions (deferred item from M2).
- [ ] The session no longer re-reads for MD5: it keeps an `IncrementalMd5` in its serialized state (`{"path","bytes","nextPart","md5State":base64}`) and `CompleteAsync` finishes it; `PutResult.ProviderHashKind = "md5"`.
- [ ] Gate; commit `M3.3: LocalFs resumable session with serialised MD5 state; contract resumable tests; FaultyAdapter session wrapping`.

## Task 4: PartBufferService, UploadLocks, UploadSessionService, UploadCommitter refactor, cleanup service

**Files:** `src/Psps.Core/Services/{PartBufferService,UploadLocks,UploadSessionService,UploadCommitter}.cs`, `UploadService.cs` (use the committer), `src/Psps.Core/Errors/TransferErrors.cs` (+`PartOutOfOrderException`, `InvalidPartException`, `UploadExpiredException`), `src/Psps.Server/Hosting/UploadCleanupService.cs`, `StartupInitializer` (enqueue cleanup at startup), `PspsExceptionHandler` mapping (409/400/410); tests `tests/Psps.Core.Tests/Services/{UploadSessionServiceTests,PartBufferServiceTests,UploadCommitterTests}.cs` with fakes (in-order parts; out-of-order within budget buffered then drained in order — assert the adapter saw parts 1,2,3 in order and the hash equals the whole content; budget exceeded → `PartOutOfOrder`; duplicate identical part idempotent; different → `InvalidPart`; complete with missing part → `PartOutOfOrder`; sha mismatch → temp deleted, row gone, reservation released; re-hydration: a fresh service instance (new fakes sharing the same index+adapter) continues an upload; expiry; abort; same-content overwrite metadata-only; single-shot still works through the committer).
- [ ] Gate; commit `M3.4: upload sessions — ordered forwarding, bounded part buffer, committer shared with single-shot, cleanup service`.

## Task 5: BlobService dedup (reference mode), namespace integration, link endpoint

**Files:** `src/Psps.Core/Services/BlobService.cs`, `NamespaceService*.cs` (delete/copy/move dedup-aware), `UploadCommitter` step 9, `src/Psps.Server/Api/Rest/FilesEndpoints.cs` (`POST /v1/files/link`), client `LinkAsync`; tests `tests/Psps.Core.Tests/Services/BlobServiceTests.cs` (add/remove reference counts; delete canonical with live refs → object moved to smallest-path reference, `IsCanonical` flips, `ProviderRef` updated; move failure → index compensated; last reference delete → object deleted + used bytes; copy with dedup on → reference, no provider copy; `dedup.mode=off` → old behaviour), `tests/Psps.Server.Tests/DedupTests.cs` (scenario 6 at HTTP level: upload same 1 MiB to two paths → one physical file under the partition dir; `stat` shows `refCount: 2`, `canonical` true/false; delete the canonical → the file now sits at the other path on disk; both `ls` and the directory agree; `link` creates a third reference and 404s for unknown hashes).
- [ ] Gate; commit `M3.5: dedup — BlobService reference mode, canonical promotion, link endpoint, dedup-aware delete/copy/move`.

## Task 6: REST uploads endpoints + client + CLI resumable cp + sync

**Files:** `src/Psps.Server/Api/Rest/UploadsEndpoints.cs`, `Dto.cs`, client methods/models, `src/Psps.Cli/Commands/{CpCommand (resumable path), SyncCommand}.cs`, `src/Psps.Cli/ResumeState.cs`; tests `tests/Psps.Server.Tests/UploadsApiTests.cs` (begin/parts/status/complete/abort/expiry/ownership/411/409/400/410/422; a 3-part upload survives `RestartAsync` between parts), `tests/Psps.Server.Tests/Cli/{ResumableCpTests,SyncTests}.cs` (cp above the threshold uses resumable; cancel the CLI mid-upload via a `CancellationToken` after part 2 of 5 → rerun resumes at part 3 (assert via `GET /v1/uploads` before rerun and the server log of parts) and the final sha matches; sync: initial upload of a tree, second run transfers nothing, modify one file → one upload, `--delete`, `--dry-run`, link shortcut used when a duplicate exists).
- [ ] Gate; commit `M3.6: REST resumable uploads, client, CLI resumable cp with resume state, sync`.

## Task 7: Acceptance — scenario 4 (kill at 40 %, resume) and buffer-budget test

**Files:** `tests/Psps.Server.Tests/Acceptance/{Scenario4ResumeTests,PartBufferBudgetTests}.cs`.
- [ ] Scenario 4 scaled: 64 MiB file, 8 MiB parts, cancel the client after ≈ 40 % (a throttling stream that cancels once 26 MiB have been sent), rerun the same `cp` → resumes from `nextPart`, final SHA-256 equals the local file's. Also a real-Kestrel variant `[Trait("Category","Perf")]` with 3 GiB? Ruling: keep the default at 64 MiB; add a Perf-trait 1 GiB variant.
- [ ] Buffer budget: `upload.partBufferBytes = 2 × partSize`; send parts 5,4,3,2 (reverse) then 1 → parts 5,4 buffered, 3 → 409 `PartOutOfOrder` with `nextPart: 1`; after part 1 arrives everything drains in order; the `partbuf` directory never holds more than the budget (poll the directory size during the test) and is empty at the end.
- [ ] Fill in the acceptance table; commit `M3.7: acceptance — resume after kill at 40 %, part buffer budget`.

## Acceptance (fill in at the end)

| Criterion | Result |
|---|---|
| Scenario 4: kill at 40 %, resume from `nextPart`, SHA-256 matches | Passes. `Scenario4ResumeTests.Killed_at_40_percent_resumes_from_next_part_and_final_hash_matches` (64 MiB default, 8 MiB parts, killed at 26 MiB ≈ 40.6 %) and the `[Trait("Category","Perf")]` `..._for_a_1_GiB_file` variant (1 GiB, killed at 410 MiB ≈ 40 %, wall time 62.35 s). Both assert the interrupted run exits `ExitCodes.Generic`, the server's `nextPart` before rerun lands exactly where the byte budget crossed mid-part, the resumed run's first PUT is for that `nextPart` (not part 1), and the final stored SHA-256 equals the local file's. |
| Scenario 6: dedup, one physical file, canonical promotion on delete, `refCount: 2` | Passes (already covered by Task 5). `DedupTests.Scenario_6_one_object_two_paths_then_deleting_the_canonical_moves_it` (one physical file, `refCount: 2`, canonical promoted to the smallest-path reference on delete) and `DedupTests.Link_creates_a_third_reference_and_404s_for_an_unknown_hash` (a second reference via `POST /v1/files/link` onto a path that already had one file uploaded to it, `refCount: 2`, 404 `BlobNotFound` for an unknown hash — despite its name, this test's own assertions reach `refCount: 2`, not 3). |
| Part buffer never exceeds budget under reverse-order parts | Passes. `PartBufferBudgetTests.Reverse_order_parts_never_exceed_the_budget_and_the_buffer_ends_empty` (`upload.partBufferBytes = 2 x partSize`, parts sent 5,4,3,2,1,2,3): parts 5 and 4 buffer; 3 and 2 are refused 409 `PartOutOfOrder` with `nextPart: 1`; part 1 forwards but nothing drains (2 and 3 were never buffered); part 2 must be resent and forwards, still nothing drains; part 3 forwards and drains the already-buffered 4 and 5. A background poll of `<dataDir>/partbuf` never observed more than the budget and found it empty after complete. Note: the brief's own summary ("after part 1 arrives everything drains in order") doesn't hold — parts 2 and 3 were rejected outright, not buffered, so the client has to resend them before 4 and 5 can drain; see task-7-report.md. |

## Rulings made during execution (controller decisions, in order)

- T2 → T4 | IUploadRepository/Upload/UploadPart vs session service | consistent; `TempPath` and `ReservationId` added to the Upload entity beyond DS §3.2 — Ruling: allowed (DS lists provider_session_json as the carrier; explicit columns are clearer) — document in DS §3.2 when T2 lands
- T7 | scenario 4 scaled to 64 MiB default + 1 GiB Perf variant | Ruling: acceptable (IP says 3 GiB via CLI; ratios preserved; Perf variant covers size)
- T6 self | sync --delete on remote = permanent delete in M3 with a warning | Ruling: interim until M6 trash; the CLI prints a warning line
- Task 2: Ruling: IReservationRepository gains DeleteUploadOrphansAsync (NOT EXISTS join on uploads); job reservations still dropped wholesale until M6.
- Task 1: review Needs fixes — Important: (1) MD5 K constants computed from Math.Sin at load (cross-platform determinism risk) → hard-code the RFC 1321 table; (2) no test that HashStateStream disposes the inner stream. Ruling: keep Length/Position delegation when the inner stream is seekable (document on the class); add "not thread-safe" notes. Fix round 1 QUEUED behind Task 2 (then the M2 fix wave). FIX_BASE=a619b6a
- Task 4: Ruling: UploadPreparer.PrepareAsync(PrepareRequest) with optional preflight; Prepared becomes public; RecordFailureAsync public on the preparer; IDedupPolicy hook with NoDedupPolicy default (Task 5 supplies BlobService); Overwrite=false at BeginAsync with an existing live node → AlreadyExists.
- Task 5: Ruling: DedupPolicySelector reads dedup.mode per call; IBlobRepository.AdjustRefCountAsync + INodeRepository.ListLiveByBlobAsync added; committer step 9 handles an existing live node via RemoveReferenceAsync; link endpoint supports overwrite.
- Task 4: Ruling for (4): when ResumeUploadAsync rejects the persisted state (provider ahead of the index), the session service aborts the upload (delete temp, release, delete row/buffers) and throws a new `UploadCorruptedException` (code UploadCorrupted, HTTP 409) telling the client to restart — cost: one more error code beyond FS §15's non-exhaustive list.
- Task 5: Ruling: (1) INodeRepository.ListByBlobAsync (all states) and force-remove clears every referencing node; (2) promotion compensation = move back best-effort, rethrow original; (3) replace-then-remove via RemoveReferenceAsync(blob, node, alsoInTransaction) — promotion move first, one tx with the removal + the caller's new node, last-reference object delete after commit — cost if wrong: BlobService API grows one overload.
- Task 4: Ruling: only a StorageException that is none of Auth/RateLimited/Unavailable/QuotaExceeded during resume means corruption; the transient subtypes rethrow unchanged (503/502 via the handler) and the session stays resumable; teardown in AbandonCorruptedAsync uses CancellationToken.None. Fix round 2 QUEUED behind the Task 5 fix. FIX_BASE=92d5fcb
- Task 6: Ruling: sync computes the local sha256 once per file to upload and tries link first; remote deletes under --delete are permanent in M3 with a one-time warning; CliEnvironment gains ResumeStatePath.
- Task 5: Ruling: the remaining shared-destination up-front removal (move and mode-off streamed copy, TryRemoveSharedDestinationAsync / UploadCommitter overwrite of a shared destination) is accepted for M3 — only a path entry (never bytes) is at risk, and M6's trash converts overwrite purges into trash entries which removes the window — cost if wrong: a rare failed move/copy leaves the destination path empty until the user retries.
- Task 6: Ruling: ⚠️ IUploadRepository.ListAllAsync has no index-level test — covered end-to-end by the ownership/all=true HTTP test; deferred minor (index test welcome in the final wave) — cost if wrong: an EF query bug would only show through HTTP.
- Task 6: Ruling: POST /v1/uploads keeps overwrite=false by default (FS §6.2 example passes overwrite explicitly; resumable begin is a deliberate create, mirrors S3 CreateMultipartUpload semantics arriving in M5) — record in FS §6.3 at M3 close — cost if wrong: one spec line.
- Task 7: implemented (commit 06c7da5, 962/962 green). Ruling: Perf 1 GiB variant runs on TestServer (the brief's real-Kestrel remark was an open question the earlier ruling closed with "keep 64 MiB default + Perf 1 GiB") — cost if wrong: no Kestrel transport coverage for the 1 GiB path beyond the M1 perf smoke. Ruling: budget test encodes the true PartBufferService behaviour (parts over budget are rejected with nextPart, never queued; 4/5 drain only after 2/3 are resent) — the brief's one-liner was loose, not a spec conflict.
- M3 final: Ruling: I1 — RemoveAsync refuses with 409 Conflict while uploads rows exist on the partition; force aborts them via the session abort path first — cost if wrong: PartitionService gains an IUploadRepository dependency.
- M3 final: Ruling: I3 — option (b): keep discard-on-mismatch, add a test driving the real crash window, soften DS §4.1, state the limitation in DS §6.2, ADR-0017; the rewind-to-recorded-bytes affordance is carried into the M4 plan (designed with the S3 session) — cost if wrong: one crash window per part leaves a session unresumable until M4.
- M3 final: Ruling: I4 — LinkAsync goes through IDedupPolicy; dedup.mode off → 404 BlobNotFound (client falls back to upload, no CLI change); FS §8.1/§13 updated — cost if wrong: link is unusable with dedup off (by design).
- M3 final: Ruling: I5+m2 — LinkRequest gains optional mtime/contentType; sync passes the local mtime; dry-run labels link-or-upload files `upload?` (no read-only probe) — cost if wrong: dry-run output slightly less precise.
- M3 final: Ruling: I6 — doc only: M6 acceptance criterion + FS §7 sentence — cost if wrong: none in M3.
- M3 final: Ruling: fix wave also takes ResumeState.Find delete, m4 (ct None after commit), m8 (log wording), and the full doc pass (FS §6.2 overwrite default, §15 UploadCorrupted, §13/§8.1 link fields, §17/§18 single-shot-max, §7 orphan-cleanup bullet, DS §6.1 check order, DS §6.3 m16, FS §17 sync --delete folders, contracts.md T6 additions). All other minors deferred per the report's triage (carried to M4 plan: I3 rewind, m16 SlowDown mapping, M2 carry-forwards b/c; M6: I6, force-remove trashed nodes).

## Deferred minors carried forward

- Task 1: minor (deferred): composite ETag vector computed via oracle not a literal; curated lengths not random sampling; version byte literal repeated
- Task 2: review Approved. minor (deferred): UpsertPartAsync read-then-write relies on the per-upload lock (comment)
- Task 3: review Approved. minor (deferred): Serialize() after Complete not guarded (IncrementalMd5.Export after Finish returns finished words); no test for a mid-part content fault after some bytes were appended
- Task 5: minor (deferred): DetachConflicting detach-after-write refactor; link not gated on dedup.mode
- Task 4: minor (deferred): comment tying the PreconditionFailed→AlreadyExists catch to the FailIfExists check
- Task 5: minor (deferred): post-commit object delete uses the request ct (use None); InMemoryIndex transaction fake is not atomic (failure tests prove pre-conditions, not rollback); force-remove flattens trashed nodes to Missing (M6); log line says "deleted" even when the delete failed; UpdatedAt not restored in promotion compensation; EF tracked-entity note mis-attributed (Restrict has no client-side effect)
- Task 6: minor (deferred): all nine minors above; the original implementer's context is gone (previous session) → fix round 1 uses a fresh implementer with brief + report + findings. QUEUED behind Task 7. FIX_BASE(T6)=5fe3f7b
- Task 7: minor (deferred): both minors above. Fix round 1 QUEUED behind Task 6 fix round 1 (resume implementer). FIX_BASE(T7)=06c7da5
- Task 6: minor (deferred): ResumeState.Find is dead code after FindByTarget (remove in the final wave)

## Final review

- Whole-milestone review (opus, on `7e7a468..f70224b` plus Task 1/2 files read from the tree, since the M2 close post-dated those commits): 0 Critical, 6 Important, 17 Minor, 4 plan/spec notes. All six Important items were fixed or documented in one wave (`M3.8`, commits `d9b89df`, `d40c7d8`, `6eda453`, `36b6423`; 971 tests) and verified by a scoped re-review (all addressed, no new breakage): buffered-part resend idempotent + `InvalidPart` on different content; partition removal refuses 409 / force-aborts live upload sessions; `link` gated on `dedup.mode` (off → 404 `BlobNotFound`); `link` carries the caller's mtime/contentType so `sync` stops re-hashing linked files; the crash window between a forwarded part and its row commit is tested, documented (DS §4.1/§6.2) and recorded as ADR-0017; overwrite crash-safety written into the M6 acceptance. Doc pass covered FS §6.2 (`overwrite` default false on `POST /v1/uploads`), §7, §8.1, §13, §15 (`UploadCorrupted`), §17, §18, DS §6.1, §6.3.
- Triage of every deferred minor is in the review report; the ones marked "fix now" were fixed in `M3.8`, the rest stand as listed above.
- Residuals carried into the M4 plan: rewind-to-recorded-bytes affordance on `IUploadSession` (closes ADR-0017's window; design with the S3 session); `PartOutOfOrder(nextPart)` vs S3 `SlowDown` mapping to be decided deliberately in M5; `FaultyAdapterControl.Reset` cannot clear faults on an already-cached adapter; server `FallbackTests` determinism rests on the default sweep interval; `UpsertPartAsync` relies on the per-upload lock (flag if S3 multipart writes parts outside `UploadLocks`); no index-level tests for `IUploadRepository.ListAllAsync`/`ListByPartitionAsync`. Carried to M6: overwrite crash-safety via trash; force-remove flattens trashed nodes to `Missing`; `sync --delete` remote deletes stop being permanent.
