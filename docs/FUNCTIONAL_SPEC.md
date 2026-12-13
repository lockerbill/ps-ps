# ps-ps — Personal Storage Proxy Server: Functional Specification

Version 1.0 · 2026-09-03 · Status: approved for implementation

This document describes **what** ps-ps does from the point of view of its user and its clients. The companion [DESIGN_SPEC.md](DESIGN_SPEC.md) describes **how** it is built, and [IMPLEMENTATION_PLAN.md](IMPLEMENTATION_PLAN.md) orders the work. Decisions and their rejected alternatives are recorded in [adr/](adr/).

Normative keywords (MUST, SHOULD, MAY) are used in the RFC 2119 sense.

---

## 1. Purpose and scope

ps-ps ("Personal Storage Proxy Server", binary/CLI name `psps`) is a single-user service that presents **many cloud storage accounts as one storage**. Each configured account (a personal Google Drive, a Cloudflare R2 bucket, an AWS S3 bucket, a OneDrive, a Dropbox, a local directory, …) is a **partition**. The user sees a single folder tree; the proxy decides which partition physically holds each file and moves files between partitions when needed.

### 1.1 Goals

1. Pool the capacity of any number of accounts across any number of providers into one namespace, so that the total capacity available to the user is the sum of all partitions.
2. Hide partitions from everyday use: the user never needs to know or care where a file lives, but can always find out and can override the choice.
3. Store files **as-is** on providers, mirroring the virtual folder tree, so that every file remains readable and browsable in the provider's own UI and the system can be rebuilt by rescanning providers.
4. Expose the storage through a first-party REST API (for the CLI and future first-party clients) and through an **S3-compatible API**, so that the existing ecosystem (rclone, Cyberduck, backup tools, any S3 SDK) works as a client with no custom code.
5. Run as a single container on a cloud VPS behind a TLS-terminating reverse proxy, reachable from anywhere over HTTPS.
6. Never lose data silently: deletes and overwrites are recoverable for a retention window, stored content is periodically verified against the index, and the index itself is snapshotted to the providers.

### 1.2 Non-goals (v1)

- Multi-user / multi-tenant operation. There is exactly one user; API keys distinguish clients, not people.
- Encryption of content or names by the proxy (see ADR-0002).
- Chunking a single file across several partitions, or replicating a file to several partitions (see ADR-0001).
- Version history. An overwrite keeps only the previous content, in the trash, for the retention window (ADR-0011).
- Desktop sync client, drive mounting, browser UI. v1 ships the server and the CLI only; the S3 surface is the "any other client" story.
- Real-time collaboration, locking, or concurrent multi-writer semantics beyond last-write-wins.

### 1.3 Terminology

| Term | Meaning |
|---|---|
| **Namespace** | The single virtual folder tree, rooted at `/`, that the user sees. |
| **Node** | An entry in the namespace: a folder or a file. |
| **Volume** | A top-level folder of the namespace (`/photos`, `/backups`). Volumes are what the S3 surface exposes as buckets. |
| **Partition** | One configured cloud storage account (provider + credentials + root location). Physically holds files. |
| **Provider / adapter** | A provider is a kind of storage (Google Drive, S3-compatible, …); an adapter is the code that talks to it. One adapter serves many partitions of that kind. |
| **Partition root** | The folder/prefix inside an account under which ps-ps stores everything. Default `ps-ps/`. |
| **Blob** | A physical stored object on a partition, identified by its SHA-256 and size. A file node references exactly one blob. |
| **Placement** | The act of choosing the partition for a new blob. |
| **Placement rule** | A user-editable rule mapping file attributes (path, extension, size) to preferred partitions. |
| **Job** | A tracked background operation (rebalance, drain, scrub, purge, snapshot, rescan). |
| **Trash** | Where deleted and overwritten file content goes until purged. |
| **Index** | The proxy's metadata database (SQLite) that holds the namespace, partitions, blobs, rules, keys, jobs. |

---

## 2. Actors and clients

- **The user (owner)** — operates the CLI, edits rules, adds partitions, reads status. Has `admin` scope.
- **First-party CLI (`psps`)** — talks to the REST API with an API key. Also the tool used to add partitions (it runs the OAuth flows).
- **Third-party S3 clients** — rclone, AWS CLI/SDKs, Cyberduck, restic, Duplicati, etc. Talk to the S3 surface with an access key / secret key pair.
- **Anonymous share recipients** — download a file through a time-limited share link with no credentials.
- **Cloud providers** — upstream systems the adapters talk to. Their outages, quotas and rate limits are inputs to behaviour, not failures of ps-ps.

---

## 3. The namespace

### 3.1 Structure

- A single tree rooted at `/`. Path separator is `/`. Paths are case-sensitive, stored as NFC-normalised UTF-8.
- Depth is unlimited by ps-ps, but each path MUST be ≤ 1024 bytes UTF-8 (S3 key limit) and each name ≤ 255 bytes.
- Names MUST NOT be empty, `.` or `..`, and MUST NOT contain `/`, NUL, or control characters U+0000–U+001F. Leading/trailing whitespace in a name is rejected. Names beginning with `.psps` are reserved (used for `.psps-trash/`, `.psps-index/`, `.psps-upload-*` temporaries and `.psps-meta.json` sidecars on providers).
- Volume names `v1`, `s`, `healthz`, `readyz`, `metrics`, `openapi` are reserved for HTTP routes and rejected.
- **Top-level folders (volumes) additionally MUST be valid S3 bucket names**: 3–63 characters, lowercase letters, digits, `-` and `.`, starting and ending with a letter or digit, no `..`, not an IP address. This is enforced on creation regardless of which API creates the folder, so the S3 mapping is always valid (ADR-0010).
- Files cannot exist at the root; the root contains only volumes. `PUT /v1/files/content?path=/x.txt` MUST fail with `400 InvalidPath`.

### 3.2 Nodes

Every node has: `path`, `name`, `kind` (`folder` | `file`), `createdAt`, `modifiedAt`, and for files: `size`, `sha256`, `md5`, `contentType`, `etag`, `partitionId`, `blobId`. Folders are explicit in the index (an empty folder exists and lists), not merely implied by file keys; the S3 surface synthesises the "common prefix" view from them. On providers, folders are created lazily when the first file lands under them on that partition (§5.2), so an empty folder is index-only and is not recoverable by rescan.

### 3.3 Semantics

- **Overwrite** — writing a file to an existing file path replaces it. The previous content goes to the trash (§7). Last write wins; there is no version list. A client that wants protection uses `If-None-Match: *` (REST) to fail with `412` if the path exists. Uploading content **identical** to what the path already holds (same SHA-256 and size) is a metadata-only update (mtime, content type, user metadata) in every dedup mode: nothing is trashed and the uploaded bytes are discarded.
- **Move / rename** — changes a node's path; a folder move moves the subtree. The physical objects on the provider are moved too, so the mirror invariant (§5.2) holds. Moving a file never changes its partition; use *migrate* (§9) for that. A file move is synchronous. A folder move is a job (the API returns `202` and a job id): the index paths change immediately, and while the job runs **both the old and the new subtree are locked** — writes (upload, mkdir, move, delete) under either prefix fail with `409 JobConflict`; reads and listings work throughout.
- **Copy** — creates a new file node with the same content. With dedup enabled (§8) no new physical object is created; the new node references the existing blob. A folder copy is a job with the destination subtree locked as above.
- **Delete** — a file delete moves it to the trash. A folder delete requires `recursive=true` if the folder is non-empty; it is a job that trashes each file, locks the subtree while running, and removes the folder nodes as its last step.
- **Missing parents** — uploads and folder creation create missing parent folders automatically (`mkdir -p`) on every API.
- **Listing** — returns direct children of a folder, or the whole subtree with `recursive=true`, paginated with an opaque cursor, sorted by name (ordinal byte order, which matches S3 lexicographic key order).
- **Timestamps** — `modifiedAt` of a file is set by the proxy on write unless the client supplies `X-Psps-Mtime` (RFC 3339) or the S3 `x-amz-meta-mtime` (rclone convention, seconds since epoch as decimal string), which are honoured and stored so that sync tools see stable mtimes.

---

## 4. Partitions

### 4.1 Definition

A partition is one account on one provider, with:

| Field | Description |
|---|---|
| `id` | Stable identifier assigned by ps-ps: a type prefix plus a ULID (e.g. `p_01J9X4M2K7Q8R3T5V6W7Y8Z9AB`). |
| `name` | User-chosen unique label (`gdrive-bill`, `r2-main`). |
| `provider` | `gdrive` · `s3` · `onedrive` · `dropbox` · `localfs` (v1). `box` is post-v1. |
| `root` | Folder/prefix inside the account, default `ps-ps/`. |
| `state` | `active` · `readonly` · `draining` · `disabled` · `unreachable` (see 4.3). |
| `capacityBytes` | Total capacity. Reported by the provider when it can (Drive, OneDrive, Dropbox); otherwise configured by the user (S3 buckets have no quota; local disks use free space unless capped). |
| `usedBytes` | Bytes ps-ps believes are stored under `root`, from the index, reconciled by rescan. |
| `providerUsedBytes` | Total used in the account as reported by the provider (includes files outside `root`), when available. |
| `headroomBytes` / `headroomPercent` | Space the proxy MUST keep free on this partition (default 2 % or 512 MiB, whichever is larger). |
| `tags` | Free-form labels usable in placement rules (`fast`, `cheap`, `free-tier`). |
| `priority` | Integer used as a tie-breaker in placement (higher first). |
| `health` | Last health-check time, result, and last error. |
| `config` | Provider-specific settings (endpoint, bucket, OAuth tokens…). Secrets are never returned by the API. |

### 4.2 Lifecycle

- **Add** — `psps partition add <provider> --name <n> [provider options]`. For OAuth providers (Drive, OneDrive, Dropbox) the authorisation is **server-mediated** (ADR-0020): the CLI opens a loopback listener, asks the server for a consent URL (`POST /v1/partitions/oauth/start`), sends the user there, and relays the authorisation code back in the `oauth` block of the create request. The server holds the OAuth client secret, exchanges the code and stores the refresh token encrypted; the CLI never handles either. A `state` is single-use and expires after ten minutes. On add, the server verifies access, creates the `root` folder if missing, reads quota, and runs an initial rescan of `root` (which is normally empty; if not, existing content is imported into the namespace — see 4.4).
- **Set state** — `active` (normal), `readonly` (reads only; nothing new is placed here, existing files stay), `draining` (readonly plus a job that migrates every file off it, §9), `disabled` (no I/O at all; files on it report `503 PartitionUnavailable`). `unreachable` is set automatically by health checks and cleared automatically when the partition responds again; it is never set by the user — `PATCH {state: "unreachable"}` is `400 Validation`.
  - **`draining` is an operation.** `PATCH /v1/partitions/{id}` `{ "state": "draining" }` writes the state *and* enqueues the `drain` job in one transaction, and answers `200` with the partition plus the header `X-Psps-Job: <jobId>` naming that job (§13). It is allowed from `active` and from `readonly`; from `disabled` or `unreachable` it is `400 Validation` ("drain needs a reachable partition"), because the job would have nothing to read from. While a `drain` is queued or running, a second such patch is `409 JobConflict` and the state write is rolled back with it — the partition is left exactly as the caller found it. Re-patching a partition that is still `draining` after its drain ended (failed, or cancelled) starts a fresh drain, which picks up whatever is left.
  - **`drained`** is a read-only field of the partition (`GET /v1/partitions/{id}`). Only the drain job ever sets it true, and only when the partition holds no blobs at all at the end of a pass *and* is still `draining`. Setting any other state clears it: a partition taking writes again is not drained. It is never settable by a client.
  - Leaving `draining` for any other state **cancels** the drain (a queued job is cancelled outright, a running one stops at its next blob) and clears `drained`.
- **Remove** — allowed only when the partition holds no live or trashed blobs (set it to `draining` first; the `409` says so) or with `--force`, which abandons the index entries for its blobs (the files then show as `missing`). Removing never deletes anything on the provider. A **trashed** node is the exception to `missing`: it keeps `state: trashed` and its trash columns, because `missing` describes a live file whose object vanished and flattening a deleted file to it would drop the entry out of the trash listing and out of the purge job at once. Such an entry still lists and still purges (index-only, since its blob row went with the partition), but restoring it is `503 PartitionUnavailable` — there is nothing left to restore from.

### 4.3 Availability and health

- Each partition is health-checked on a schedule (default every 5 minutes) and after any failure. A health check is a cheap authenticated call (Drive `about.get`, S3 `HeadBucket`, …) that also refreshes `capacityBytes`/`providerUsedBytes`.
- Transient provider errors (HTTP 429, 5xx, network) are retried with exponential backoff. Repeated failures open a circuit breaker and mark the partition `unreachable`; while unreachable it is skipped for placement, and reads of its files fail fast with `503 PartitionUnavailable` (the error body names the partition).
- Authentication failures (expired/revoked OAuth grant, bad keys) mark the partition `unreachable` with `authFailure: true` and surface prominently in `psps status`; the user re-authorises with `psps partition reauth <name>`, which runs the same server-mediated flow as an add and replaces `config.refreshToken` only. A health check runs straight after, and the partition returns to the state it was in before the grant lapsed.

### 4.4 Importing existing content

If a partition's `root` already contains files when it is added (or when a rescan finds objects the index does not know), they are **imported**: a node is created at the corresponding virtual path. If the virtual path is already occupied by a live node (on any partition), the found object is moved into that partition's trash (`.psps-trash/`, §7) as a trash entry with `reason: import-conflict` and `originalPath` set to the virtual path, and the conflict is reported in the rescan result; the user restores it elsewhere with `--to` if wanted. Import never overwrites existing nodes.

An imported file needs a `sha256` and an `md5` (the latter is its ETag, §6.1). Whatever the provider's listing already reports is used as is; if either is missing, the object is read back once, streaming, and both are computed from that single pass — so a provider that reports both (Drive) costs no reads at all and one that reports neither (LocalFs) costs exactly one. Names are NFC-normalised on the way in (ADR-0015), so a provider holding a decomposed name is imported under the composed one. An object whose provider path cannot be a virtual path — a top-level folder that is not a valid bucket name (ADR-0010), a file sitting directly in `root` with no folder above it — is reported as `skipped` with the reason logged, and the walk carries on.

Adding a partition tests the root with ONE non-recursive listing stopped at its first item; when the root turns out to hold something, the import is a `rescan` job rather than part of the request, because the number of objects is unbounded. A listing that FAILS is treated as an empty root and logged as a Warning: the health check has already passed, and refusing to add the partition over an unreadable listing would be a worse answer than adding it and leaving `psps partition rescan` to an operator.

The same is true while a `drain` is queued or running. `rescan` and `drain` are mutually exclusive whatever partition each one names (§11), and a partition is `active` — so a drain target — the moment it is added, so the initial import is **skipped**, with a Warning naming the partition and the drain, rather than started beside it. The add itself is never refused over a drain; the operator runs `psps partition rescan` once the drain has finished.

---

## 5. Placement

### 5.1 When placement happens

Placement chooses a partition for each **new blob**: on every upload that is not a dedup hit. Copy, move, rename and restore never trigger placement. Migration (§9) chooses a target partition with the same algorithm, excluding the source.

### 5.2 Mirror invariant

For every live file node whose blob is *canonical* for it (see §8), the provider holds an object at `<root>/<virtual path minus leading slash>` on the node's partition, with identical bytes. Folder nodes exist on the provider on every partition that holds at least one file under them (adapters create parents lazily). This invariant is what makes provider UIs browsable and rescans possible.

### 5.3 Placement rules

Rules are an **ordered list**. Each rule has:

```yaml
- name: photos-to-drive
  enabled: true
  match:
    pathPrefix: /photos/          # optional; matched against the full virtual path
    pathGlob: "/photos/**/*.raw"  # optional; glob over the full path (supports * ** ? [..])
    extensions: [jpg, jpeg, heic] # optional; case-insensitive, without dot
    minSize: 0                    # optional, bytes
    maxSize: 5GiB                 # optional, bytes or IEC suffix
  targets:                        # ordered preference list
    - partition: gdrive-bill      # by name
    - tag: free-tier              # any partition with tag, ordered by free space desc then priority
  fallback: most-free             # most-free | fail   (default most-free)
```

A rule matches when **all** of its present `match` conditions hold. The first matching rule is used. If no rule matches, the built-in default applies: `targets: []`, `fallback: most-free`.

### 5.4 Algorithm

Given a new blob of size `S` (may be unknown, see 5.5):

1. Determine the first matching rule (or the default).
2. Build the **candidate list**: expand `targets` in order (a `partition` target contributes that partition; a `tag` target contributes all partitions with that tag sorted by free space descending, then `priority` descending, then name). Then, if `fallback: most-free`, append every remaining `active` partition sorted the same way. Deduplicate keeping first occurrence.
3. Remove candidates that are not `active`.
4. Remove candidates whose `free = capacityBytes − usedBytes − reservedBytes − headroom` is `< S` (skip this filter when `S` is unknown).
4a. Skip a candidate whose adapter requires the upload's total length declared up front (OneDrive's resumable fragments) when `S` is unknown, recording it rejected with reason "provider requires a declared upload size" — the same treatment as step 4's filter, just decided during step 6 once each candidate's adapter is in hand rather than from the partition row alone. An explicit override naming such a partition has no fallback by construction, so it still ends in `507 InsufficientStorage` naming that partition and the reason.
5. If the list is empty → fail the upload with `507 InsufficientStorage`, body listing why each partition was rejected.
6. Reserve `S` bytes on the first candidate and **prepare** the upload there (ensure the parent folder exists, open the provider's upload/resumable session, pre-flight quota where the provider reports it). If preparation fails with a *capacity* error (provider reports quota exceeded) or a *partition unavailable* error, release the reservation, record the outcome on the partition (capacity: record a capacity shrink (`capacityShrunkBytes` = `usedBytes`) that caps the effective capacity until the next successful health check; unavailable: open the breaker), and continue with the next candidate. Fallback is only possible **before the request body is consumed** — the proxy cannot rewind a client stream — so a capacity or availability failure raised while bytes are being transferred is returned to the client as `507 InsufficientStorage` / `503 ProviderError (retryable)` after the same partition bookkeeping, and the client simply retries: placement will then skip that partition. An *authentication* error is not a fallback candidate — only capacity and availability are — so it is returned to the client, but the partition is still marked unhealthy with `authFailure` set and an out-of-band health check is requested, which is what opens the breaker. For resumable uploads the session stays resumable on the same partition after transient errors.
7. On completion, release the reservation and add the actual size to `usedBytes`.

An explicit override is available: a client MAY send `X-Psps-Partition: <name|id>` (REST) or `x-amz-meta-psps-partition` (S3). The override is treated as a rule whose `targets` is just that partition and `fallback: fail`; overriding to a `readonly` partition fails with `409 PartitionReadOnly`.

### 5.5 Uploads of unknown size

A REST resumable upload MAY omit `size`; single-shot uploads MUST send `Content-Length`. S3 `PutObject` always has a length; S3 multipart total size is unknown until completion. For unknown sizes step 4 is skipped, the first candidate is chosen, and no reservation is made; if the provider rejects a part for capacity the upload fails with `507` and the client must abort (parts already uploaded are discarded). Rules MAY reference size, so an unknown size does not match any rule that has `minSize`/`maxSize`. A provider whose resumable protocol needs the total declared up front (step 4a) cannot take such an upload at all — an S3 multipart upload in particular never declares one — so that partition is filtered out of the candidate list rather than being tried and failed.

### 5.6 Testing rules

`GET /v1/rules/evaluate?path=&size=` and `psps rules test <path> [--size]` return the matching rule and the ordered candidate list with each partition's free space and any exclusion reason, without uploading anything.

---

## 6. Data transfer

### 6.1 Single-shot upload (REST)

`PUT /v1/files/content?path=/vol/dir/file.ext` with the body as content. `Content-Length` is REQUIRED (`411` otherwise). Optional headers: `Content-Type`, `X-Psps-Sha256` (hex; on mismatch the upload is rejected with `422 ChecksumMismatch` and nothing is stored), `X-Psps-Mtime`, `X-Psps-Partition`, `If-None-Match: *`. Response `201 Created` (or `200 OK` on overwrite) with the node JSON and `ETag`. Bytes are streamed to the provider as they arrive; the proxy never stores the whole file locally. Recommended for files up to `upload.singleShotMaxBytes` (default 256 MiB); larger single-shot uploads are accepted but not resumable.

### 6.2 Resumable upload (REST)

1. `POST /v1/uploads` `{ "path": "...", "size": 123456789 | null, "sha256": "…"?, "contentType": "…"?, "mtime": "…"?, "partition": "…"?, "overwrite": true }` → `201` `{ "uploadId", "partSize", "nextPart": 1, "expiresAt" }`. `partSize` (default 32 MiB) is fixed for the session; every part except the last MUST be exactly `partSize` bytes. `overwrite` defaults to **`false`**: beginning a resumable upload is a deliberate create, mirroring S3 `CreateMultipartUpload`. Single-shot `PUT /v1/files/content` (§6.1) overwrites by default unless `If-None-Match: *` is sent.
2. `PUT /v1/uploads/{uploadId}/parts/{n}` with the part body (`Content-Length` required). Parts SHOULD be sent in order. A part that is not the next expected part is accepted only if the proxy has buffer budget (see DESIGN §6.3) — otherwise `409 PartOutOfOrder` with `nextPart`. Re-sending an already-received part with the same size and MD5 is idempotent (`200`); different content for an already-received part number is rejected with `400 InvalidPart`.
3. `GET /v1/uploads/{uploadId}` → `{ nextPart, bytesReceived, partSize, expiresAt }` — used to resume after a client crash or network loss.
4. `POST /v1/uploads/{uploadId}/complete` `{ "sha256": "…"? }` → `201` with the node JSON. Verifies the full-content SHA-256 against the one supplied at start or here; on mismatch the object is deleted from the provider and `422 ChecksumMismatch` is returned.
5. `DELETE /v1/uploads/{uploadId}` aborts and releases provider resources.

Sessions expire after `upload.sessionTtl` (default 24 h) of inactivity and are cleaned up by a job. Uploads survive proxy restarts: if the proxy dies after a part reached the provider but before that part was recorded, resuming rewinds the provider session back to the last recorded part and the client simply re-sends that one part. Only a provider object that has lost bytes the proxy already hashed is unrecoverable — then the session is torn down and the next request returns `409 UploadCorrupted` (the client starts a new upload). See DESIGN §6.2 and ADR-0017.

### 6.3 Download

`GET /v1/files/content?path=` streams the file with `Content-Length`, `Content-Type`, `ETag`, `Last-Modified`, `Accept-Ranges: bytes`, `X-Psps-Sha256`, `X-Psps-Partition`. `Range` requests (single range) are honoured with `206`. `If-None-Match` / `If-Modified-Since` return `304`. `HEAD` returns the headers only.

### 6.4 Hashing and ETags

The proxy computes SHA-256 and MD5 of every blob while streaming it in. `sha256` is the identity used for dedup and integrity. `etag` follows S3 conventions so that S3 clients validate transfers correctly: for single-shot uploads it is the MD5 hex; for multipart uploads it is `<md5-of-concatenated-part-md5s>-<partCount>` computed over the parts as the client sent them. The REST API exposes both `sha256` and `md5` on every file node.

---

## 7. Trash

- Deleting a file, or overwriting it, moves the *previous* content to the trash rather than deleting it from the provider. Overwrite is therefore crash-safe: the previous content is in the trash **before** the new object is committed, so a failure at the commit seam can never destroy it — the price is that a failure *after* the trash move leaves the path empty and the previous content recoverable from the trash rather than still in place. Physically the object is moved to `<root>/.psps-trash/<nodeId>/<original name>` on the same partition, next to a small sidecar `<root>/.psps-trash/<nodeId>/.psps-meta.json` (`originalPath`, `reason`, `trashedAt`, `sha256`, `size`), so the provider UI shows it and a rescan can rebuild the trash entry with its original path. A trashed node keeps its row but leaves the folder tree: its `parent_id` is cleared, so deleting the folder it was in does not have to wait for the trash.
- A trash entry records `originalPath`, `trashedAt`, `reason` (`delete` | `overwrite` | `import-conflict`), size and partition. Trashed bytes still count against the partition's `usedBytes`.
- With dedup (§8) a blob may be referenced by several trashed and live nodes; the physical object is deleted only when its **last** reference is purged. Until then, purging one trashed node just drops that reference (moving the object to another trashed node's slot if the purged one was holding it).
- **Restore** — `POST /v1/trash/{id}/restore` `{ "toPath"?: "…" }` moves the content back to `originalPath` (or `toPath`). The body is **optional**: both its fields have defaults, so a request with no body and no content type at all — what `curl -X POST` sends — means "put it back where it came from". If the destination exists as a file, restore fails with `409 Conflict` unless `overwrite: true` is sent, in which case the current content is trashed in turn; a destination that is an existing **folder** is a `409 Conflict` either way. The object comes back out of the trash slot it is in, on the partition it is already on — a restore never re-places a file and never changes any partition's `usedBytes` (trashed bytes already counted). That partition must be `active` or `readonly`: a restore adds no bytes, so read-only is no obstacle, but `disabled`, `unreachable` and `draining` answer `503 PartitionUnavailable`, refused before the destination is touched. A partition that was force-removed altogether answers the same (§4.2, ADR-0019).
- **Purge** — `DELETE /v1/trash/{id}` deletes one named entry immediately and needs `rw`, the mirror of the `rw` delete that created it; `POST /v1/trash/purge` `{ "olderThan": "P30D" }` bulk-purges and answers `{ "purged": n }`, and needs **`admin`** — it is unbounded, irreversible and destroys entries the caller never named, which is strictly more destructive than the `permanent=true` delete the admin gate already protects. `olderThan` is a required ISO-8601 duration (`P30D`, `PT1H`, `PT0S` for everything, which is valid); a missing value, prose, a negative duration, or one too large to hold is `400 Validation`. A scheduled job purges entries older than `trash.retention` (default 30 days). A purge whose entry would have to re-home its object onto a **live** path that a folder job has locked is refused (`409 JobConflict`) for a single purge, and skipped — and purged by the next sweep — by the bulk and scheduled ones.
- Once a trash slot is empty — its object and its sidecar have gone — the slot directory `<root>/.psps-trash/<nodeId>/` is offered to the adapter's empty-folder cleanup, so a purge leaves nothing behind in the provider's own UI. Removing an empty **folder** is not an object delete and is not on the list below; the adapter takes it only when nothing is under the prefix, and a refusal never fails the purge.
- **Permanent delete** — `DELETE /v1/files?path=&permanent=true` skips the trash. It requires `admin` scope.
- **The complete list of code paths that delete an object from a provider** (everything else only moves or copies): trash purge and permanent delete of a last reference (`BlobService.DeleteLastReferenceAsync`, the object and, when the node held it in a trash slot, its sidecar); discarding an upload temporary (`.psps-upload-*`) on abort, checksum mismatch, dedup hit, or expiry via the `upload-cleanup` job; cleaning up a brand-new object whose index commit failed after it had already been moved to its final path (`UploadCommitter.CommitNewObjectAsync`, and `BlobMigrator` when a migration's commit does not go through) — it is at its final name, not a `.psps-upload-*` one, so the previous bullet does not cover it, and nothing in the index points at it; removing a trash sidecar (`.psps-trash/<nodeId>/.psps-meta.json`) whose slot has been emptied by a restore or a re-home — trash bookkeeping, never file content; deleting the source after a successful migration; deleting the source half of a copy+delete move on providers without native rename; removing an S3 empty-folder marker object in `DeleteFolderIfEmptyAsync` when nothing else lives under the prefix (ADR-0018); clearing the destination name before a **Google Drive, OneDrive or Dropbox** `MoveAsync`/`CopyAsync` — none of the three offers a dependable rename-over (Drive has none at all and happily leaves a second file with the same name; Graph's server-side `replace` would match names case-insensitively, so ps-ps sends `@microsoft.graph.conflictBehavior: fail` and Graph answers `nameAlreadyExists`; Dropbox never overwrites on `move_v2`/`copy_v2` and answers `to/conflict/file`), so every object already carrying EXACTLY the destination name is deleted and the `files.update`/`files.copy`, the `PATCH`/`POST …/copy`, or the `move_v2`/`copy_v2` follows (ADR-0021; on Dropbox the occupant is deleted by id, and never when it is the very object being moved — see DESIGN §7.5), which is the provider's way of performing the atomic overwrite `IStorageAdapter.MoveAsync` promises and therefore deletes only content the caller had already asked to replace (a **folder** carrying the destination name is never cleared — deleting a folder on any of them would take its whole subtree with it, so the move or copy is refused instead and nothing is deleted; and because all three match names case-insensitively, an occupant whose name differs from the destination's **only by case** — a different object in ps-ps' tree, which nobody asked to replace — is never cleared either: the clearing compares the provider's own spelling with the destination's ordinally and refuses the move or copy as a conflict, deleting nothing); and index snapshot retention. Rescan and scrub never delete anything (they may *enqueue* `upload-cleanup`).
- Listing: `GET /v1/trash?cursor=&limit=&pathPrefix=`, newest first. `pathPrefix` is a **folder** filter on `originalPath`: a value that does not already end in `/` gets one appended, so `/vol/photos` selects what was under `/vol/photos/` and not also what was under `/vol/photos-2024/`.

---

## 8. Deduplication and integrity

### 8.1 Dedup (mode `reference`, default; `off` available)

- When an upload completes and a live blob with the same `sha256` and `size` already exists on any *active or readonly* partition, the new node **references the existing blob** and the just-uploaded object is deleted from the provider. (The bytes still travel through the proxy once; dedup saves storage, not bandwidth.) Clients that know the hash up-front can avoid the transfer: `POST /v1/files/link` `{ "path", "sha256", "size", "overwrite"?, "mtime"?, "contentType"? }` creates a node referencing an existing blob and returns `404 BlobNotFound` if there is none. `overwrite` (default `false`) is required to replace a live node at `path`. `mtime` and `contentType` are the new node's metadata; omitted, it inherits the canonical node's — clients that mirror a local file (`psps sync`) SHOULD send the local `mtime`, or every later run will see a mismatch and re-hash the file. Under `dedup.mode: off` no blob is ever reused, so `link` always returns `404 BlobNotFound` and the client uploads normally.
- Each blob has exactly one **canonical node**: the node whose path is where the object physically lives on the provider. Additional nodes referencing the blob are *references*. `GET /v1/files/stat` reports `canonical: true|false` and `refCount`.
- If the canonical node is deleted or trashed while other live references exist, ps-ps promotes another live reference to canonical by **moving the physical object to that reference's path** (a provider move, or copy+delete). Moving or renaming the canonical node moves the object with it and needs no promotion. If no live reference remains, the object goes to the trash normally and stays there until the last (trashed) reference is purged (§7).
- Because references exist only in the index, a rescan-based rebuild recovers canonical files but not references. Index snapshots (§11) preserve them. This trade-off is recorded in ADR-0013; `dedup.mode: off` avoids it at the cost of duplicate storage.

### 8.2 Integrity scrub

- A **scrub** job walks blobs and verifies them against the provider. Level `metadata` (default weekly) compares existence, size and the provider's own hash where the provider exposes one usable (Drive md5Checksum, S3 ETag — MD5 for single-part objects, composite ETag for multipart ones — OneDrive quickXorHash — see DESIGN §7.6, Dropbox content_hash). Level `full` (on demand, or a configurable sample percentage weekly) downloads the blob and recomputes SHA-256.
- On providers **without a native hash** (LocalFs, and any other adapter advertising none), `metadata` can only confirm that the object is there and the right length: it records `ok` with the detail `size only` rather than a bare `ok` that would read as "the bytes are right". `full` is the level that catches corruption there. Two hashes of different kinds are never compared for the same reason, so a blob whose stored hash came from a different provider also verifies `size only` until a `full` pass re-learns it.
- Each blob records `lastVerifiedAt` and `verifyStatus` (`ok` · `missing` · `size-mismatch` · `hash-mismatch` · `unverifiable`). `unverifiable` means the provider could not answer at all — an outage, an expired token, a rate limit — and is deliberately not a verdict about the data: a scrub that cannot reach a provider must never record that as loss. **A weaker check never overrules a stronger finding**: a `size only` pass leaves a blob already recorded as `hash-mismatch` exactly as it is, advancing `lastVerifiedAt` and appending `(size only re-check)` to the detail, because it looked at the length and not at the content. It does clear `missing` and `size-mismatch`, which are precisely what it verified. Only a `full` pass, or a `metadata` pass with a comparable provider hash, may clear `hash-mismatch` — remediation is manual, so the finding has to survive every weekly sweep until somebody acts on it.
- Nodes with a non-`ok` blob are flagged in listings (`integrity` field) and counted in `psps status` and `GET /v1/status`.
- A blob on a partition that is `disabled`, `unreachable` or already `drained` is **skipped**, not condemned: its row is left exactly as it was and it is counted in the job's `skipped`. A sampled `full` scrub counts the blobs its sample did not draw the same way, so `checked + skipped` is always the whole walk.
- Scrub never modifies or deletes data — it makes no provider call but `stat` and `read`, and it is absent from the §7 list of code paths allowed to delete a provider object. Remediation is manual (`psps integrity list`, re-upload) or via a future repair feature.

---

## 9. Rebalancing and migration

- **Migrate one file** — `POST /v1/files/migrate` `{ "path", "toPartition" }` (admin) streams the blob from its current partition to the target through the proxy, verifies SHA-256 on arrival, updates the index, then deletes the source object. If the blob has references, all of them move with it (it is the blob that migrates) — node paths never change. Runs as a job (`202` + the job row); the file remains readable from the source throughout, because the index still points at the source object until the commit. The target must be `active`: a `readonly` or `draining` one is `400 Validation`, while a `disabled` or `unreachable` target — like a `disabled` or `unreachable` **source** — is `503 PartitionUnavailable`, which a bulk mover skips and retries rather than treating as a decision to change. A blob already on the target, a folder path, or a path a folder job has locked are refused before the job exists (`400`, `400`, `409`).
  - The commit is a **compare-and-swap**: nothing holds the blob row for the minutes a transfer takes, so the committing transaction re-reads it and writes only if its partition, holder and `providerRef` are still the ones the copy started from — and, for a trashed holder, only if that node is still trashed with the `providerRef` it had then. If another actor re-homed, moved or migrated the blob meanwhile, the transaction rolls back, the copy on the target is cleaned up and the step reports a conflict — which a `drain` or `rebalance` skips and a single `migrate` fails on, because the user asked for that one file.
  - A **SHA-256 mismatch** on arrival aborts the move: only the copy just written to the target is deleted, the blob is marked `hash-mismatch` (§8.2) and the **source is never touched** — a migration that cannot prove it copied the right bytes must not delete the only copy there is.
  - Deleting the source is **best effort and last**: the index already describes the target copy, so a provider that refuses the delete leaves a stray object for the scrub to report rather than undoing a migration that has already committed. A trashed file migrates its `.psps-trash/<nodeId>/` slot and its sidecar the same way.
- **Drain** — setting a partition to `draining` enqueues a job that migrates every blob off it, one at a time, through the same mover a single `migrate` uses. Targets are chosen per blob by the placement algorithm with the source excluded, so the rules apply to the move exactly as they would to a fresh upload; a trashed holder is placed by its `originalPath`, and its `.psps-trash/<nodeId>/` slot and sidecar move with it, so the entry keeps listing (against its new partition) and keeps restoring. Node paths, share links and reference counts are untouched throughout — it is the blob that moves. When the partition holds nothing, it reports `drained: true` and may be removed.
  - The drain stops **between blobs**, never inside one: a cancel takes effect at the end of the blob in flight, a crash resumes after the last blob finished (the one that was in flight is simply walked again), and an operator who takes the partition back out of `draining` ends the job `succeeded` with what it did move.
  - A blob that cannot be moved **right now** — nothing has room for it (`507`), a partition is switched off or unreachable (`503`), a folder job holds its holder's path (`409`), its row changed under the copy, or its bytes do not hash to what the index records — is **skipped** and the drain carries on, as is a blob whose index rows no longer say where it belongs. A pass that skipped something but moved something else earns another pass, however many have run: it made progress, and each pass that runs again has strictly fewer blobs to move than the one before it. Only a pass that moved nothing fails the job, with the count and the last reason (which names the blob); the partition keeps its blobs and is **not** marked `drained`.
  - The job's `result` is `{ "migrated", "bytes", "passes" }`.
- **Rebalance** — `POST /v1/rebalance/plan` `{ "mode": "rules" | "even", "dryRun": true }` computes a plan: `rules` moves every blob whose canonical path, evaluated against the *current* rules, matches a rule that names a different partition in its **explicit** `targets` (fallback ordering never triggers a move), so editing rules and rebalancing re-homes existing content — a rule's explicit targets are read as NAMED whatever state those partitions are in, so a blob already on one is never moved, while only an `active` target can receive a move; `even` moves blobs so that every active partition ends at approximately the same fill percentage. The plan lists moves with sizes and estimated bytes transferred (`{ "id", "mode", "moves": [{ "blobId", "from", "to", "size" }], "estimatedBytes", "expiresAt", "appliedJobId" }`; `from`/`to` are partition **ids**). `POST /v1/rebalance/apply` `{ "planId" }` enqueues it. Plans expire after 1 h, and planning is what sweeps the expired ones away; an expired plan is `404` whether or not the sweep has reached it. A plan that has been **applied** is kept as the job's record and never swept — the job re-reads it on every attempt, and a rebalance resumed after a crash is easily older than the hour — though the API still answers `404` for it once it has expired.
  - `dryRun: true` computes the plan and stores **nothing**: `id` and `expiresAt` come back null and there is nothing to apply. Anything else stores the plan and hands out its id; a stored plan becomes a job exactly once (a second `apply` is `409 Conflict`, and `rebalance` is a singleton kind, so a second apply while one is running is `409 JobConflict`).
  - Eligibility for `even`: only `active` partitions whose **effective capacity is known** — a partition whose provider reports no quota has no fill percentage, so it is neither a source nor a destination and its blobs stay. Headroom and existing reservations are subtracted from what a destination can take, so a plan never fills a partition past the line uploads respect, and a move is only planned when it strictly reduces the spread between the fullest and the emptiest partition. Because blobs are indivisible, the plan gets as close to the mean as the file sizes allow.
  - A **trashed** holder is moved by `even` (its slot occupies the partition like any other object) but never by `rules`: there is no live path to evaluate a rule against.
  - Applying is a job that executes the moves in order through the same mover a single `migrate` uses, checkpointing after each. The plan is up to an hour old, so every move is re-checked when its turn comes: a blob that is no longer on the partition the plan named, or that is gone, or that cannot move right now (no room, a partition switched off, a locked holder path, a superseded row, a target that has since been made read-only) is **skipped** and counted, never a reason to abandon the rest. The job's `result` is `{ "moved", "skipped", "bytes" }`.
- All migration jobs respect a global bandwidth cap (`jobs.maxBytesPerSecond`, default unlimited) and per-partition concurrency of 1.

---

## 10. Share links

- `POST /v1/shares` `{ "path", "expiresIn": "P7D" | "expiresAt": "…", "maxDownloads"?: 10, "password"?: "…" }` → `201` `{ "id", "url", "expiresAt", "path", "maxDownloads", "hasPassword" }`. Only files can be shared in v1, and a share always expires: exactly one of `expiresIn` (an ISO-8601 duration) and `expiresAt` (RFC 3339) must be given — neither, both, or a `maxDownloads` below 1 is a `400 Validation`. `url` is `<origin>/s/<token>`, where the origin is `server.publicUrl` (§18) or, when that is unset, the scheme and host of the request that asked for the link — a guess, so the server logs one Warning per process when it makes it. **This response is the only place the token is ever returned**: the index keeps only its SHA-256, so a lost link cannot be recovered, only replaced.
- `GET /s/{token}` (and `HEAD`) is **unauthenticated**, streams the file with the same headers as §6.3 including `Range` support and `Content-Disposition: attachment; filename*=…` — except that it emits **no `X-Psps-*` header**: `X-Psps-Partition` and `X-Psps-Sha256` are operator metadata, and the partition name in particular is the one thing the `503` below deliberately withholds, so the success path does not hand it to the same anonymous caller either. If a password is set, the request MUST carry `?p=<password>` or `Authorization: Bearer <password>`; otherwise `401`. On this route the `Authorization: Bearer` channel carries the share password and nothing else — a Bearer value beginning `psps_` is an API key attached by an operator's tooling, so it is read as "no password supplied" rather than counted as a wrong one against the lockout; a share password that itself begins `psps_` can still be supplied as `?p=`. Expired, revoked, exhausted, or dangling (file trashed) links return `404` with no further detail.
- A share follows the **node**, not the path: moving/renaming the file keeps the link valid; trashing it invalidates the link until restored.
- **What counts as a download**: one `GET` that actually starts streaming a body (`200` or `206`), counted after the password and conditional checks and before the first byte. A `HEAD` and a `304 Not Modified` never count, and neither does a request that fails any check. A range request counts as one download however many bytes it asks for. The count is a single conditional update, so two requests racing for the last permit cannot both get it: the loser is answered `404`, not a truncated body.
- **The answers.** `401` when a password is required and the request carried none or the wrong one (`WWW-Authenticate: Bearer realm="psps-share"`); `404` `share not found` for a token that is unknown, malformed, revoked, expired, exhausted or dangling — identical in every case, so holding a token tells you nothing about a share you do not have; `429` with `Retry-After` when the IP or token rate limit trips, or after 10 wrong passwords for one share, which locks that share for 15 minutes (DESIGN §9.4). The one other answer the route can give is `503`, when the partition holding the file is disabled or unreachable (§4.2). That is a backend outage rather than a fact about the share, so it is reported honestly instead of being disguised as a `404` — an operator disabling a partition is routine, and a real outage has to stay debuggable. Its envelope says only that the storage is unavailable: no share detail, and no internal partition name. Revoking or expiring a share touches the share record only — the file itself is never deleted.
- `GET /v1/shares?cursor=&limit=` (default `limit` 100, max 1000) → `{ "items": […], "nextCursor" }`, newest first. Each item is `{ id, nodeId, path, state, expiresAt, maxDownloads, downloads, hasPassword, createdAt, revokedAt, lastAccessAt }` — `state` is one of `active` · `expired` · `revoked` · `exhausted` · `dangling`, computed and never stored, and `path` is null for a dangling share. No item carries a token or a URL. `DELETE /v1/shares/{id}` → `200` with that same shape, `state: "revoked"`; it is idempotent, a second revoke keeps the first one's timestamp, and an unknown id is `404`. Download count and last access are recorded. All three need `rw`.
- Share endpoints are rate-limited per client IP (`share.rateLimitPerMinute`) and per token (`share.tokenRateLimitPerMinute`, DESIGN §9.4). A refused request is the §15 envelope with code `RateLimited` and a `Retry-After` header in seconds — the same pair the password lockout answers with, so a client backs off the same way whichever tripped. The per-IP limit is only per-IP when the server can see the client's address: behind a reverse proxy with `server.trustedProxies` unset (§18) every request keys to the proxy, so `share.rateLimitPerMinute` degrades to one global budget for all share traffic and a single downloader can `429` everyone else. The server logs one Warning at startup when `server.publicUrl` is set and `server.trustedProxies` is empty.

---

## 11. Index snapshots, restore and rescan

- **Snapshot** — a job (scheduled, default daily at 03:00 server time, and on demand via `POST /v1/index/snapshot`) writes a consistent copy of the SQLite index, gzip-compressed, to `<root>/.psps-index/psps-index-<UTC timestamp>.db.gz` on every partition tagged `index-backup` (or, if none is tagged, on every active partition). The last `index.snapshotsToKeep` (default 14) per partition are retained. Secrets inside the snapshot (OAuth tokens, S3 secrets) are encrypted with the server's master key (DESIGN §9.1), so a snapshot is useless without that key.
- **Restore** — there are two ways in, and both install the snapshot as `<dataDir>/psps.db` and then refuse to go on if that file already exists ("index already present; refusing to overwrite"): a restore is an act of recovery, and replacing a live index because a flag was left set would lose everything the index knows.
  - `psps index restore --from localfs|s3 <provider options> --data-dir <dir> [--root ps-ps] [--snapshot <name>] [--list]` — for a machine with no server at all. It uses temporary credentials supplied on the command line (the same options `psps partition add localfs|s3` takes; `--secret-key` may come from `PSPS_S3_SECRET_KEY`) to list `.psps-index/` on one account, picks the newest snapshot or the one `--snapshot` names, and unpacks it into the data directory. `--list` prints what is there and installs nothing. It warns when the data directory has neither a `master.key` nor `PSPS_MASTER_KEY`, because the index's provider secrets are encrypted with that key and the server will refuse an index it cannot read.
  - `PSPS_RESTORE_FROM=<file>` (env only, §18) — the server installs that file, a `.db.gz` or a plain `.db`, before it migrates anything. The master-key fingerprint check that follows rejects a snapshot taken under a different key.

  Either way, the server must then be started with the master key the snapshot was taken with; partitions are verified with a health check, and a `rescan` of every partition SHOULD be run to reconcile anything written after the snapshot.
- **Rescan** — `POST /v1/partitions/{id}/rescan` `{ "adoptMissingAsDeleted": false }` (`psps partition rescan <name> [--adopt-missing-as-deleted]`; `psps index rescan` runs it for every partition, one after another) lists the provider tree under `root` and reconciles with the index: objects unknown to the index are imported (§4.4); index nodes whose object is missing are flagged `missing`; size differences, and provider-hash differences where both sides name the same algorithm, are flagged `mismatched`; `.psps-trash/` contents are reconciled as trash entries — a slot the index still knows is matched, one it does not is rebuilt from its `.psps-meta.json` sidecar keeping the slot's own node id, and a slot with no readable sidecar is `skipped`; `.psps-index/` is stepped over; stale `.psps-upload-*` temporaries (older than `upload.sessionTtl`, referenced by no in-progress upload, and with an mtime the provider actually reports) are counted and ONE `upload-cleanup` job is enqueued. The partition's `usedBytes` is recomputed from the blob rows at the end, and any correction is logged with both figures.
  The job `result` is `{ imported, missing, mismatched, conflicts, staleTemporaries, trashRebuilt, skipped, matched }`. `skipped` counts objects the rescan could not account for — an unusable name, a sidecar-less trash slot, one path whose reconciliation failed — each logged; one bad path never abandons the walk.
  Rescan itself never deletes index entries or provider objects; `adoptMissingAsDeleted` moves index entries for missing objects to a `missing` state that hides them from listings, while the blob keeps its `missing` finding for `psps integrity list`. A rescan re-queued after a crash starts the walk from the top (a provider listing has no resume point) and its counts start again with it — reconciling an object twice is free, because the second pass sees the first pass's import as a match. Rescan is refused with `409 JobConflict` while any job that names that partition holds path locks on it (a folder move/copy/delete, a migrate); a lock-free job such as a scrub does not hold it back. A rescan is also refused while a drain is active, because a drain writes onto partitions it did not declare — the targets it places blobs on — and entering `draining` is likewise refused while a rescan is running.
- **Rebuild from nothing** — if both the server and all snapshots are lost, `psps index rebuild` creates an empty index, re-adds partitions from user-supplied credentials, and rescans each. Canonical files, non-empty folders and trash entries (with original paths, from the sidecars) are recovered; empty folders, dedup references, share links, API keys and rules are not.

---

## 12. Authentication and authorisation

### 12.1 API keys (REST)

- Created only through the CLI on the server host (or via an existing `admin` key): `psps auth key create --name laptop --scope rw` prints the key **once**, in the form `psps_<8-char prefix>_<32-byte base64url secret>`. The server stores only a SHA-256 hash.
- Sent as `Authorization: Bearer psps_…`.
- Scopes: `ro` (read/list/download), `rw` (`ro` + write/move/delete-to-trash/uploads/shares), `admin` (everything: partitions, rules, keys, permanent delete, index, jobs). A key has exactly one scope.
- Keys can be listed, renamed and revoked; revocation is immediate.

### 12.2 S3 credentials

- `psps auth s3 create --name rclone --scope rw` prints an access key id (`PSPS` + 16 uppercase alphanumerics) and a 40-character secret once. Secrets are stored encrypted (the server must be able to recover them to verify signatures).
- The S3 surface verifies AWS Signature Version 4 (header and pre-signed query forms) exactly as S3 does; region is accepted as any string but `auto`/`us-east-1` are documented. Scopes map as for API keys; `admin` is not available to S3 credentials.

### 12.3 Bootstrap

The first `admin` key is created with `psps auth key create` run locally against the server's data directory (no server auth needed because it has filesystem access) or is read from `PSPS_BOOTSTRAP_ADMIN_KEY` on first start.

### 12.4 Transport

The server listens on plain HTTP on a private port and MUST be deployed behind a TLS-terminating reverse proxy (Caddy in the reference deployment). It trusts `X-Forwarded-*` headers only from configured proxy addresses. Requests over plain HTTP from non-loopback, non-proxy sources are rejected unless `server.allowInsecure=true`; that decision is made from the peer address alone, so a forwarded header from anyone else cannot lift it. An IPv4 address matches its IPv4-mapped IPv6 spelling (`::ffff:a.b.c.d`) either way round. The server sends no `Strict-Transport-Security` header of its own — the TLS proxy does (DESIGN §9.4, §12).

---

## 13. REST API reference (v1)

Base path `/v1`. JSON request/response bodies, `application/json; charset=utf-8`. All errors use the envelope in §15. Paths are passed as the `path` query parameter (URL-encoded, absolute, e.g. `path=%2Fphotos%2F2025`). A POST or PATCH sent with no `Content-Type` is read as an empty JSON body, so every endpoint whose body is optional (rescan, trash purge, trash restore, scrub, rebalance plan/apply, config patch) can be called with no body at all — `curl -X POST` — and still answers JSON.

| Method & path | Scope | Purpose |
|---|---|---|
| `GET /v1/status` | ro | Totals (capacity/used/free across partitions), partition summaries, integrity counts, job counts, version. |
| `GET /healthz`, `GET /readyz` | none | Liveness / readiness (readiness fails until the index is open and migrations applied). |
| `GET /metrics` | ro (none when `metrics.allowAnonymous`) | Prometheus text exposition, format 0.0.4, of the DS §13 metric families (requests, bytes in/out per partition, provider requests by outcome, free bytes per partition, jobs by kind and status, open upload sessions, part-buffer bytes). No label ever carries a path, key, token or query string (ADR-0028). Only `GET` is routed: `metrics` stays a reserved bucket name. |
| `GET /v1/files?path=&recursive=&cursor=&limit=` | ro | List children (default `limit` 1000, max 5000). |
| `GET /v1/files/stat?path=` | ro | Node metadata incl. partition, blob, `canonical`, `refCount`, `integrity`. |
| `HEAD/GET /v1/files/content?path=` | ro | Download (§6.3). |
| `PUT /v1/files/content?path=` | rw | Single-shot upload (§6.1). |
| `POST /v1/files/link` | rw | Create node from an existing blob by hash: `{ path, sha256, size, overwrite?, mtime?, contentType? }` (§8.1). `404 BlobNotFound` when nothing matches, including whenever `dedup.mode` is `off`. |
| `POST /v1/files/move` `{from,to,overwrite?}` | rw | Move/rename file or folder. Returns node, or `202` + job for subtrees. |
| `POST /v1/files/copy` `{from,to,overwrite?}` | rw | Copy file (dedup-aware) or folder subtree (`202` + job). |
| `DELETE /v1/files?path=&recursive=&permanent=` | rw (`permanent` needs admin) | Delete to trash. |
| `POST /v1/folders` `{path}` | rw | Create folder (and parents). Idempotent. |
| `POST /v1/files/migrate` `{path,toPartition}` | admin | Migrate blob (§9). `202` + job. |
| `POST /v1/uploads`, `PUT /v1/uploads/{id}/parts/{n}`, `GET /v1/uploads/{id}`, `POST /v1/uploads/{id}/complete`, `DELETE /v1/uploads/{id}` | rw | Resumable upload (§6.2). |
| `GET /v1/uploads` | rw | List in-progress uploads for this key. |
| `GET /v1/trash` | ro | List trash entries (§7). |
| `POST /v1/trash/{id}/restore`, `DELETE /v1/trash/{id}` | rw | Restore an entry, or purge one named entry (§7). |
| `POST /v1/trash/purge` | admin | Bulk purge by age — unbounded and irreversible, so it is gated like `permanent=true` (§7). |
| `GET /v1/partitions`, `GET /v1/partitions/{id}` | ro | List/inspect (secrets redacted). |
| `POST /v1/partitions`, `PATCH /v1/partitions/{id}`, `DELETE /v1/partitions/{id}?force=` | admin | Manage (§4). A create body carrying `oauth: { state, code }` finishes an OAuth flow: the server exchanges the code and fills in the refresh token itself (§4.2). A patch that sets `state: draining` answers `200` with the partition and the header `X-Psps-Job: <jobId>` — the drain it started (§4.2, §9). Not `Location`, which would read as a redirect away from the partition this body describes. |
| `POST /v1/partitions/oauth/start` `{provider, redirectUri, clientId?, clientSecret?}` | admin | Begin an OAuth flow → `{ state, authorizationUrl }`. `clientId`/`clientSecret` default to `providers.<kind>.*` (§18). |
| `POST /v1/partitions/{id}/health`, `POST /v1/partitions/{id}/rescan` | admin | Actions. |
| `POST /v1/partitions/{id}/reauth` `{redirectUri}`, `POST /v1/partitions/{id}/reauth/complete` `{state, code}` | admin | Re-authorise an existing partition (§4.3): the first returns `{ state, authorizationUrl }`, the second exchanges the code, replaces `config.refreshToken` and re-runs the health check, returning the partition. |
| `GET /v1/rules`, `PUT /v1/rules` | ro / admin | Read/replace the whole ordered rule list (validated atomically). |
| `GET /v1/rules/evaluate?path=&size=` | ro | Dry-run placement (§5.6). |
| `POST /v1/rebalance/plan`, `GET /v1/rebalance/plans/{id}`, `POST /v1/rebalance/apply` | admin | §9. |
| `GET /v1/shares`, `POST /v1/shares`, `DELETE /v1/shares/{id}` | rw | §10. |
| `GET /s/{token}`, `HEAD /s/{token}` | none | Public share download (§10). Ranges and conditionals as §6.3; always `Content-Disposition: attachment`, and never any `X-Psps-*` header. A `HEAD` returns the headers and counts as no download. |
| `GET /v1/jobs?status=&kind=`, `GET /v1/jobs/{id}`, `POST /v1/jobs/{id}/cancel`, `POST /v1/jobs/{id}/requeue` | ro / admin | Jobs (§16). `requeue` answers `202` with the queued row and `Location: /v1/jobs/{id}`; it is a `409 Conflict` for anything that is not `failed` or `cancelled`, and a `409 JobConflict` when the kind is a singleton with one already active. |
| `POST /v1/integrity/scrub` `{level, partition?, samplePercent?}` | admin | Start a scrub job. `GET /v1/integrity/issues` lists non-ok blobs. |
| `POST /v1/index/snapshot`, `GET /v1/index/snapshots` | admin | §11. |
| `GET /v1/auth/keys`, `POST`, `DELETE /{id}` ; `GET /v1/auth/s3`, `POST`, `DELETE /{id}` | admin | Credentials (§12). |
| `GET /v1/config`, `PATCH /v1/config` | admin | Runtime-tunable settings (trash retention, headroom defaults, schedules, dedup mode). |

Node JSON:

```json
{
  "path": "/photos/2025/beach.jpg",
  "name": "beach.jpg",
  "kind": "file",
  "size": 4194304,
  "sha256": "9f86d0…",
  "md5": "d41d8c…",
  "etag": "\"d41d8c…\"",
  "contentType": "image/jpeg",
  "createdAt": "2026-09-03T04:12:00Z",
  "modifiedAt": "2026-08-30T10:00:00Z",
  "partition": { "id": "p_01J9X4M2K7Q8R3T5V6W7Y8Z9AB", "name": "gdrive-bill" },
  "blobId": "b_01J9X4N0C2D4E6F8G0H1J3K5M7",
  "canonical": true,
  "refCount": 1,
  "integrity": "ok",
  "state": "live"
}
```

---

## 14. S3-compatible API

### 14.1 Mapping

- **Bucket ⇔ volume** (top-level folder). `ListBuckets` lists volumes; `CreateBucket` creates a volume; `DeleteBucket` deletes an *empty* volume (`BucketNotEmpty` otherwise); `HeadBucket` checks existence. **Empty means no objects**: a volume with no live file under it is empty even when folder nodes remain, because those are not objects the client can delete; they are removed with the volume.
- **Key ⇔ path below the volume**, without leading slash. `/photos/2025/a.jpg` ⇔ bucket `photos`, key `2025/a.jpg`.
- Folders are exposed as common prefixes when `delimiter=/` is used; explicit folder nodes are additionally returned as zero-byte keys ending in `/` **only** when `list-type=2` is called without a delimiter (matches what rclone/Cyberduck expect for "directory markers"). A `PutObject` of a zero-length key ending in `/` creates a folder node. A folder is addressable only as `<key>/`, and a file only as its bare key: `GET`/`HEAD`/`CopyObject` of a folder's bare key is `NoSuchKey`, and so is `GET`/`HEAD`/`CopyObject` of `<file key>/` — the two spellings are exclusive in both directions, which is what listing and `DeleteObject` already assume. **`DeleteObject` of `<key>/` never touches keys under the prefix** — it removes the folder node when it is empty and otherwise succeeds while changing nothing, exactly as deleting a directory marker on S3 leaves the prefix's objects alone.
- Both **path-style** (`https://host/photos/2025/a.jpg`) and **virtual-hosted-style** (`https://photos.host/2025/a.jpg`, when `s3.virtualHostBase` is configured) addressing are supported.

### 14.2 Supported operations

`ListBuckets`, `CreateBucket`, `DeleteBucket`, `HeadBucket`, `GetBucketLocation`, `ListObjectsV2` (and legacy `ListObjects` v1), `HeadObject`, `GetObject` (with `Range`, conditional headers), `PutObject`, `CopyObject` (same or cross bucket; `x-amz-metadata-directive`), `DeleteObject`, `DeleteObjects` (multi), `CreateMultipartUpload`, `UploadPart`, `UploadPartCopy` (a part copied from a byte range of an existing object: `x-amz-copy-source`, `x-amz-copy-source-range`, and the four `x-amz-copy-source-if-*` conditions → `412`), `ListParts`, `ListMultipartUploads`, `CompleteMultipartUpload`, `AbortMultipartUpload`. Everything else returns `NotImplemented` (501) with the standard S3 XML error body.

Unsupported-but-tolerated: `PutBucketVersioning`/`GetBucketVersioning` (`GET` returns the empty `VersioningConfiguration` S3 gives a bucket that never had versioning — *not* `Suspended`, which tells a client that old versions may exist and sends it to `?versions`), `GetBucketAcl`/`GetObjectAcl` (a canned full-control grant to the single owner `psps`) and `PutBucketAcl`/`PutObjectAcl` (accept, no-op, because some tools call them). Tagging is really implemented rather than tolerated: `PutObjectTagging`/`GetObjectTagging`/`DeleteObjectTagging` and their bucket equivalents, plus `PutObject`'s `x-amz-tagging` header, all store the set as one reserved metadata entry (`psps-tags`, holding the `k=v&k2=v2` form) which is never returned as an `x-amz-meta-*` header.

Subresources psps has no answer for are recognised by an allow-list of the query keys that are *parameters* (`prefix`, `uploadId`, the presigning `X-Amz-*`, …); anything else names an operation, so a key the server does not know can never be dropped and the request read as the plain method. Lifecycle, CORS, policy, replication, acceleration, object lock, `?versions` and `?torrent` are 501, as is *writing* any of the tolerated configurations. Four reads answer 404 with the code clients special-case as "never configured" — `?encryption` → `ServerSideEncryptionConfigurationNotFoundError`, `?website` → `NoSuchWebsiteConfiguration`, `?publicAccessBlock` → `NoSuchPublicAccessBlockConfiguration`, `?ownershipControls` → `OwnershipControlsNotFoundError` — and three answer 200 with the empty document S3 returns: `?requestPayment`, `?logging`, `?notification`. Reading a subresource needs only the `ro` scope; writing one needs `rw`.

A user-facing guide to all of this — pointing rclone, the AWS CLI and Cyberduck at the server — is `docs/s3-api.md`.

### 14.3 Semantics

- Object metadata: `Content-Type`, `x-amz-meta-*` (stored on the node, ≤ 2 KiB total — the object's tag set is stored there too and counts against the same 2 KiB), `x-amz-meta-mtime` honoured as modification time.
- ETag rules as in §6.4. `x-amz-checksum-sha256` on `PutObject`/`CompleteMultipartUpload` is verified and reflected.
- Multipart: parts 1–10000, min 5 MiB except last, MAY arrive out of order and concurrently (bounded buffering, DESIGN §6.3). `x-amz-meta-psps-partition` on `CreateMultipartUpload`/`PutObject` overrides placement.
- `UploadPartCopy`: the part's content is the source object named by `x-amz-copy-source` (`/bucket/key` or `bucket/key`, URL-encoded; a `?versionId=` other than `null` is `InvalidArgument`), whole or the inclusive `x-amz-copy-source-range: bytes=first-last`. A range in any other form is `InvalidArgument`, and so is one reaching past the end of the source (`400`, as AWS and MinIO answer it, not a `GET`'s `416 InvalidRange`; it is never shortened to fit). A missing source key (or a folder) is `NoSuchKey` naming the source, a missing source bucket `NoSuchBucket` naming that bucket (as AWS answers it), a failed `x-amz-copy-source-if-*` condition `412 PreconditionFailed`, and an `ro` credential `AccessDenied`. A part can wait behind another part of the same upload, so the source is looked up again just before it is read (ADR-0034): a source deleted, purged or overwritten while the part waited is `NoSuchKey` too, and nothing of it is read or stored. A copied part is an ordinary part from then on: same ordering and buffering rules, same part-size rules, and the response `<CopyPartResult>` carries the part's MD5 as its `ETag`, exactly what `UploadPart` returns.
- `CopyObject` names its source with the same `x-amz-copy-source` rules as `UploadPartCopy`: a `?versionId=` other than `null` is `400 InvalidArgument`, because there are no versions and copying the current bytes instead would copy the wrong thing. A missing source key is `NoSuchKey` naming the source, and a missing source bucket `NoSuchBucket` naming that bucket, exactly as for `UploadPartCopy`.
- `DeleteObject` trashes; there is no versioning so `x-amz-delete-marker` is never set.
- Errors use S3 XML error bodies with the closest standard `Code` (`NoSuchKey`, `NoSuchBucket`, `BucketAlreadyExists`, `InvalidBucketName`, `EntityTooLarge`, `SlowDown`, `ServiceUnavailable`, `InvalidAccessKeyId`, `SignatureDoesNotMatch`, …) and a `x-amz-request-id`.
- `507`-class placement failures are reported as `ServiceUnavailable` with message `InsufficientStorage: …` because S3 has no dedicated code.

### 14.4 Conformance target

The acceptance bar is that these work end-to-end against the proxy with LocalFs partitions: `rclone` (`copy`, `sync`, `check`, `lsl`, `mount` read-only), `aws s3 cp/sync/ls/rm` with the AWS CLI v2, `s3cmd` basic operations, and the AWS SDK for .NET high-level `TransferUtility`. See IMPLEMENTATION_PLAN M5.

---

## 15. Errors

REST errors return the appropriate HTTP status with:

```json
{ "error": { "code": "InsufficientStorage", "message": "No partition can accept 5.2 GiB", "details": { "rejected": [ { "partition": "gdrive-bill", "reason": "free 1.1 GiB < 5.2 GiB" } ] }, "requestId": "01J…" } }
```

Codes (non-exhaustive): `InvalidPath`, `NotFound`, `BlobNotFound`, `AlreadyExists`, `Conflict`, `PreconditionFailed`, `ChecksumMismatch`, `LengthRequired`, `PartOutOfOrder`, `InvalidPart`, `UploadExpired`, `UploadCorrupted`, `InsufficientStorage`, `PartitionUnavailable`, `PartitionReadOnly`, `RuleValidation`, `Unauthorized`, `Forbidden`, `RateLimited`, `ProviderError` (with `provider`, `providerStatus`, `retryable`), `JobConflict` (e.g. draining a partition that is already draining), `IndexBusy`, `Internal`.

A move, copy, folder move, trash restore, upload, or provider-side folder creation performed during a write whose target differs only by letter case from a different live sibling on a partition whose provider matches names case-insensitively answers `409 Conflict`. A refused move, copy, folder move or restore changes nothing (a restore with `overwrite` trashes nothing); a refused upload changes nothing on any provider, but may leave its empty parent folders behind in the index (they hold no content). A plain folder creation (`mkdir`) is index-only and is not checked: an empty folder lives on no partition. A case-only rename of a **folder** (`/vol/a` → `/vol/A`) is also refused with `409 Conflict`, before anything changes, when any content under it lives on such a partition: providers have no folder rename ps-ps can drive, so the provider folder could not follow the new spelling. Rename it through a temporary name instead (`/vol/a` → `/vol/tmp` → `/vol/A`). A case-only rename of a file, and of a folder that is empty or whose content lives only on case-sensitive partitions, is allowed. A migration (`migrate`, `drain`, `rebalance`) whose file would land beside such a sibling on its target is refused the same way before any byte is copied; a `drain` fails its pass and names the blob in the job's `error` (it tries only its first-choice target, so the operator resolves it with a rename, a placement rule or `psps migrate --to` another partition, and requeues), and a `rebalance` counts it in `skipped` and logs it at Warning. A provider that refuses a name on its own (`StorageConflictException`, DS §5.4) also answers `409 Conflict` on REST, carrying `provider`, `providerStatus` and `retryable` in `details` (`false` for a name conflict, `true` for a provider lock such as OneDrive's `423 Locked`, which clears on its own), and `409 OperationAborted` on S3; it is never a `502 ProviderError`.

A `RateLimited` response also carries `Retry-After`, in seconds: the time left in the rate-limit window, or the time left on a share's password lockout (§10).

`IndexBusy` is `503` with `details.retryable: true` and `Retry-After: 1`: under heavy concurrent writing, the index could not take a write within its busy timeout of 5 seconds (DESIGN §4, ADR-0035). The write that timed out was not applied, and retrying the same request is safe. Reads never get it. On S3 the same condition is `503 SlowDown` (§14.3).

Every response carries `X-Request-Id`; every log line for that request carries the same id.

---

## 16. Background jobs

Jobs are visible via the API and CLI with `id`, `kind`, `status` (`queued` · `running` · `succeeded` · `failed` · `cancelled`), `progress` (`{ done, total, bytesDone, bytesTotal, currentItem }`), `result` (the succeeded handler's own report — a rescan's counts, a drain's totals, a snapshot's name — null for anything that has not succeeded), timestamps and `error`. Kinds: `folder-move`, `folder-copy`, `folder-delete`, `migrate`, `drain`, `rebalance`, `scrub`, `trash-purge`, `index-snapshot`, `rescan`, `upload-cleanup`, `health-check`. Long jobs checkpoint progress so a restart resumes rather than restarts. At most one `drain`, `rebalance`, `scrub`, `index-snapshot`, `trash-purge` or `upload-cleanup` runs at a time — a second request for one is `409 JobConflict`, which is what a second `PATCH {state: draining}` gets while a drain is active (§4.2); at most one job performs I/O against a given partition at a time (except health checks).

**A folder job that ends `cancelled` or `failed` leaves a consistent, usable tree, not a broken one.** It stops between files, never inside one, and it releases its locked prefixes the moment it reaches a terminal status, so the affected paths are writable again immediately. For a `folder-move` the index is **already** at the new paths — the rewrite committed with the job row — and each file's stored location is its own `provider_ref`, which the job updates one file at a time, so every file reads correctly whether or not its turn came: the tree is simply part-way through. A `folder-delete` has trashed some of the subtree and left the rest live, and the folders themselves survive until every file under them has gone. A `folder-copy` has created part of the destination and left the source untouched. Nothing is lost and nothing is unreadable in any of the three.

The way to finish an unfinished folder job is to **re-queue it**: `POST /v1/jobs/{id}/requeue` (admin, `psps jobs requeue <id>`) puts a `failed` or `cancelled` job back in the queue, and it resumes from its checkpoint, skips what it already did, and completes. The requeue keeps `checkpoint_json` — that is the whole point of it — and clears `error`, `finishedAt` and `cancelRequested`; a job in any other state is a `409 Conflict`, and a singleton kind whose peer is already queued or running is a `409 JobConflict`, the same rule an enqueue obeys. There is no AUTOMATIC retry (except the re-scheduled housekeeping jobs) and no automatic rollback: a part-done move is not undone, because undoing it would be the same unbounded amount of work as finishing it, with nothing gained.

---

## 17. Command-line interface

`psps` is a single binary. `psps serve` runs the server; every other command is a REST client. Configuration for the client: `--server <url>` / `PSPS_SERVER`, `--key` / `PSPS_API_KEY`, or a profile in `~/.config/psps/profiles.toml` (`psps profile set-server`, `psps profile set-key`, `psps profile use <name>`). `psps config` is reserved for *server* runtime settings. Remote paths are written `ps:/photos/2025` (the `ps:` prefix distinguishes them from local paths in `cp`/`sync`). Output is human-readable by default; `--json` gives machine output; exit code is non-zero on any error.

| Command | Notes |
|---|---|
| `psps serve [--data-dir] [--listen]` | Run server. |
| `psps status [--integrity] [--jobs]` | Totals and partitions. |
| `psps ls [-l] [-R] ps:/path` · `stat` · `cat` · `mkdir [-p]` · `mv [--no-wait]` · `rm [-r] [--permanent] [--no-wait]` | Namespace ops. A folder operation on a subtree that holds files is a job (§3.3): `mv` and `rm` wait for it and exit on its outcome, unless `--no-wait` says to print the job id and return at once. |
| `psps cp [-r] <src> <dst> [--no-wait]` | Local⇄remote, remote⇄remote. Shows progress; uses resumable uploads above `singleShotMaxBytes`; `--partition` override; `--sha256` verify; `--single-shot-max <bytes>` (or `PSPS_SINGLE_SHOT_MAX`) overrides the resumable threshold for this run; resumes an interrupted upload if the same path/size is retried within the session TTL. A remote→remote folder copy is a server-side job, which `cp` waits for unless `--no-wait`; passing `--partition` keeps the file-by-file client path, because a server-side copy moves no bytes and so cannot honour a placement override. |
| `psps sync <src> <dst> [--delete] [--dry-run]` | One-way, hash+size+mtime based, local⇄remote. `--delete` removes **files** only: an empty destination folder left behind by a deleted subtree is not removed. `--dry-run` prints `upload?` for a file that would be uploaded *or* linked, because only the server can tell the two apart. |
| `psps partition add gdrive|s3|onedrive|dropbox|localfs --name <n> [...]` | `gdrive`: `[--root --client-id --client-secret --no-browser --priority --tag]`. The CLI opens a loopback listener on `127.0.0.1`, prints the consent URL and opens a browser at it; `--no-browser` prints the URL only (headless hosts, SSH sessions). `--client-secret` may be supplied through `PSPS_GDRIVE_CLIENT_SECRET` instead, so it stays out of shell history; with neither, the server's own `providers.gdrive.*` client is used and the request is refused with a 400 naming the missing setting if there is none. The secret never leaves the machine it is given to: the server exchanges the code (ADR-0020). `s3`: `--endpoint --bucket --access-key --secret-key --capacity [--region --path-style --storage-class --priority --tag]` (`--capacity` is required because buckets report no quota; `--secret-key` may be supplied through `PSPS_S3_SECRET_KEY` instead, so the secret stays out of shell history — see `docs/providers/s3.md`). `onedrive`: `[--root --client-id --client-secret --drive-id --tenant --no-browser --priority --tag]`. Same loopback-listener flow as `gdrive`, but the registered application is a PUBLIC client (ADR-0022): `--client-secret`/`PSPS_ONEDRIVE_CLIENT_SECRET` exist only for a confidential registration a tenant admin insists on, and the flow works with just `--client-id` (or the server's `providers.onedrive.clientId`) and no secret anywhere. `--drive-id` targets a specific drive (e.g. a SharePoint document library) instead of the signed-in user's own; `--tenant` sets the Entra ID authority the consent URL, the code exchange and every later refresh all use (default `common`; a single-tenant or personal-account-only registration needs its own) — see `docs/providers/onedrive.md`. `dropbox`: `[--root --app-key --app-secret --no-browser --priority --tag]`. Same loopback-listener flow, and the registered app is a PUBLIC client (ADR-0022) exactly like `onedrive`: `--app-secret`/`PSPS_DROPBOX_APP_SECRET` exist only for a confidential app, and the flow works with just `--app-key` (or the server's `providers.dropbox.appKey`) and no secret anywhere — see `docs/providers/dropbox.md`. `localfs`: `--path [--capacity]`. |
| `psps partition list|show|set-state|drain [--no-wait]|remove [--force]|rescan [--adopt-missing-as-deleted]|health|reauth [--no-browser]|tag` | §4, §11. `drain <name|id>` sets the partition to `draining` and waits for the job, printing `drained <name> (n blobs, m bytes)`; `--no-wait` prints the job id for `psps jobs watch`. `set-state <name|id> draining` is the same patch without the wait, and prints the job it started. `reauth <name|id>` runs the authorisation flow again for a partition whose OAuth grant has expired or been revoked and replaces its refresh token (§4.3). |
| `psps rules list|edit|import <file>|export|test <path> [--size]` | `edit` opens `$EDITOR` on YAML and validates before saving. |
| `psps trash list [--path-prefix] [--limit] [--cursor]` · `restore <id> [--to ps:/…] [--overwrite]` · `purge --older-than <duration>\|--all` · `delete <id>` | §7. A bulk `purge` needs its window said out loud: without `--older-than` or `--all` it prints usage and exits 2, because the obvious default (the configured retention) would delete content the user never named. It also needs an **admin** key; `delete <id>` needs only `rw`. |
| `psps share create ps:/path [--expires 30s\|45m\|12h\|7d\|P7D] [--expires-at <RFC3339>] [--max-downloads n] [--password pw]` · `list [--cursor] [--limit]` · `revoke <id>` | §10. `create` prints the URL on its own line — the one place the token is ever shown — then `expires <yyyy-MM-dd HH:mm> UTC` and, when set, `max downloads n` / `password protected`; `--expires` and `--expires-at` together is a usage error. `list` prints a table (`ID STATE PATH DOWNLOADS EXPIRES CREATED`, downloads as `n/max` or `n`) and never a token or a URL. `revoke` prints `revoked <id>`. |
| `psps migrate ps:/path --to <partition>` · `psps rebalance plan [--mode rules|even] [--dry-run]` · `psps rebalance apply <planId> [--no-wait]` | §9. `plan` prints the moves as a table and the plan id with the estimate; `--dry-run` prints without storing anything, so there is no id. `apply` waits for the job and reports `moved n (m bytes), skipped k`. |
| `psps scrub [--level metadata|full] [--partition] [--sample 5]` · `psps integrity list` | §8.2. |
| `psps jobs list|show|cancel|requeue|watch <id>` | §16. `requeue <id>` re-queues a failed or cancelled job from its checkpoint (admin) and prints `<id> re-queued`; `watch` follows it from there. |
| `psps index snapshot [--no-wait]` · `list` · `restore --from localfs\|s3 <provider options> --data-dir <dir> [--root] [--snapshot] [--list]` · `rebuild` · `rescan` | §11. `snapshot` starts the job and waits for it, printing the name the copy was written under — the name `restore --snapshot` takes; `list` shows every snapshot the server knows it has left on a partition. `restore` is the only command that talks to a provider itself instead of to a server, because it exists for the case where there is no server: it exits 4 rather than overwrite an index that is already in the data directory. |
| `psps auth key create|list|revoke` · `psps auth s3 create|list|revoke` | §12. |
| `psps config get|set` | Server runtime settings (`GET/PATCH /v1/config`). |
| `psps profile set-server|set-key|use|list` | Client-side connection profiles. |

---

## 18. Configuration (server)

Sources in precedence order: runtime overrides stored in the index `settings` table (written by `PATCH /v1/config` / `psps config set`; only the runtime-tunable keys listed below with a dotted name), environment variables (`PSPS_` prefix, `__` for nesting), `appsettings.json` in the data directory, defaults. `GET /v1/config` reports each tunable key's effective value and its source (`setting` · `env` · `file` · `default`). Key settings:

| Setting | Default | Meaning |
|---|---|---|
| `dataDir` | `/data` | Holds `psps.db`, `master.key`, part buffer, logs. |
| `PSPS_MASTER_KEY` (env only) | unset | Overrides `master.key` (hex or base64, 32 bytes). |
| `PSPS_BOOTSTRAP_ADMIN_KEY` (env only) | unset | Creates the first admin key on first start. |
| `PSPS_RESTORE_FROM` (env only) | unset | Path of an index snapshot to install on start (§11). |
| `PSPS_SEED_PARTITIONS` (env only) | unset | JSON list of partitions to create on start if they do not exist yet (dev/compose); shape below the table. |
| `server.listen` | `http://0.0.0.0:8080` | |
| `server.allowInsecure` | `false` | Accept non-loopback plain HTTP without a trusted proxy. |
| `server.publicUrl` | required | Used in share URLs and OAuth redirect URIs. Unset, a share URL falls back to the requesting scheme and host and the server logs one Warning per process saying so. |
| `server.trustedProxies` | `[]` | Addresses allowed to set `X-Forwarded-*`. Left empty behind a reverse proxy, every request keys to the proxy's address, so the per-IP share limit (`share.rateLimitPerMinute`, §10) degrades to a single global budget for all share traffic. The server logs one Warning at startup when this is empty while `server.publicUrl` is set. Forwarded-header processing reads this list once, at startup: a change reaches it only after a restart (the server logs the count it started with). |
| `s3.virtualHostBase` | unset | e.g. `s3.example.com` to enable `bucket.s3.example.com`. |
| `metrics.allowAnonymous` | `false` | `GET /metrics` without an API key. Off by default because partition names and free space are operator data (ADR-0028). Start-time only (environment `PSPS_METRICS__ALLOWANONYMOUS` or `appsettings.json`); not a runtime-tunable, so `PATCH /v1/config` refuses it. |
| `upload.partSize` | 32 MiB | REST resumable part size. |
| `upload.singleShotMaxBytes` | 256 MiB | CLI threshold. The CLI overrides it per run with `psps cp --single-shot-max <bytes>` or `PSPS_SINGLE_SHOT_MAX` (client-side env var, not a server setting). |
| `upload.partBufferBytes` | 1 GiB | Disk budget for out-of-order parts. |
| `upload.sessionTtl` | 24 h | |
| `upload.cleanupSchedule` | `*/10 * * * *` | cron expression for the `upload-cleanup` job (expired sessions, orphaned part buffers, abandoned `.psps-upload-*` temporaries). |
| `placement.defaultHeadroomPercent` / `defaultHeadroomBytes` | 2 / 512 MiB | |
| `dedup.mode` | `reference` | `reference` · `off`. |
| `trash.retention` | 30 d | |
| `trash.purgeSchedule` | `0 4 * * *` | cron expression for the `trash-purge` job, which purges every trash entry past `trash.retention`. |
| `integrity.metadataScrubSchedule` | weekly | cron expression. |
| `integrity.fullScrubSchedule` | weekly | cron expression for the sampled full scrub. |
| `integrity.fullScrubSamplePercent` | 2 | |
| `jobs.maxConcurrent` | 4 | Global running-job cap. |
| `index.snapshotSchedule` | daily 03:00 | |
| `index.snapshotsToKeep` | 14 | |
| `health.interval` | 5 m | |
| `jobs.maxBytesPerSecond` | 0 (unlimited) | |
| `share.rateLimitPerMinute` | 60 | `/s/{token}` requests per client IP per minute. |
| `share.tokenRateLimitPerMinute` | 10 | `/s/{token}` requests per token per minute, on top of the per-IP budget. |
| `providers.gdrive.clientId/clientSecret` | required to add Drive partitions | Your own Google Cloud OAuth client — a confidential client, so both are required. |
| `providers.onedrive.clientId` / `providers.dropbox.appKey` | required to add an OneDrive/Dropbox partition | Neither provider issues a client secret to a desktop application: the public identifier alone is enough, and the exchange authenticates with PKCE instead (ADR-0022). No `clientSecret`/`appSecret` setting is needed or read for these two. |

`PSPS_SEED_PARTITIONS` is a JSON array of objects with exactly the properties of a `POST /v1/partitions` body
— `name`, `provider` and `config` required; `root`, `tags` and `priority` optional; property names are
case-sensitive and anything else is refused. It is meant for providers that need no interactive consent
(LocalFs, S3); OAuth providers are added with `psps partition add` (ADR-0027):

```json
[
  {"name": "local-a", "provider": "localfs", "tags": ["local"], "config": {"path": "/data/local-a", "capacityBytes": 5368709120}},
  {"name": "minio", "provider": "s3", "priority": 1,
   "config": {"endpoint": "http://minio:9000", "bucket": "psps-dev", "accessKeyId": "…", "secretAccessKey": "…", "capacityBytes": 10737418240}}
]
```

On every start, after the bootstrap admin key, each entry whose `name` is not already a partition is created
exactly as `POST /v1/partitions` would create it (config validation, secret encryption, pre-flight, initial
import of a root that already holds files). An entry whose name exists is skipped with one Information log
line — even if its config differs, because seeding creates and never edits — so leaving the variable set
across restarts is safe. An entry that cannot be parsed, or that the create refuses, fails startup with an
error naming the entry (its index and property, or its `name`; never a config value), and the server never
becomes ready. Entries earlier in the list that were created stay created.

Seeds are for development or throwaway credentials. The variable lives in the container's environment, so
`docker inspect` (and anyone who can run it) reads every secret in it, and a Compose file that interpolates
credentials into the JSON splices them in as plain text: they must not contain `"` or `\`. A production
deployment adds its partitions through the API (`POST /v1/partitions`, `psps partition add`) and leaves
`PSPS_SEED_PARTITIONS` unset.

---

## 19. Non-functional requirements

- **Memory** — steady-state under 300 MiB with ten partitions and 1 M nodes; per-transfer buffering bounded by `partSize` × concurrent transfers.
- **Throughput** — a single upload or download MUST be able to saturate a 1 Gbit/s VPS link to an S3-compatible provider; overhead of the proxy MUST be < 10 % vs direct.
- **Listing** — listing a folder of 10 000 children returns the first page within 200 ms from the index; recursive listing of 1 M nodes streams pages without loading them all in memory.
- **Durability** — the index is written with SQLite WAL and synchronous=NORMAL at minimum; an unclean shutdown loses at most the last in-flight transaction. No operation acknowledges a write to the client before the provider has acknowledged the object and the index row is committed.
- **Restart safety** — resumable uploads, jobs, and reservations survive restarts; on start the server reconciles reservations against upload sessions.
- **Observability** — structured JSON logs with request ids; `/metrics` in Prometheus format (requests, bytes in/out per partition, provider errors, job states, free bytes per partition), behind an `ro` key unless `metrics.allowAnonymous` (§13, §18).
- **Security** — no directory traversal (paths are normalised and validated before use), secrets never logged or returned, constant-time key comparison, share endpoint rate-limited, dependency vulnerability scan in CI.
- **Portability** — one Docker image (`linux/amd64`, `linux/arm64`); the CLI also ships as native executables for Windows, macOS and Linux.

---

## 20. Acceptance scenarios

`docs/ACCEPTANCE.md` maps each scenario below to the automated test(s) that run it, what they scale the
numbers down to, and which half (if any) stays a manual procedure.

1. Add three LocalFs partitions of 1 GiB, 2 GiB and 5 GiB. Upload 30 files of 200 MiB with no rules → files land such that no partition exceeds capacity − headroom and the fuller partitions are used last; `psps status` sums to the expected totals.
2. Add rule `/photos/** → gdrive-bill`; upload to `/photos/a.jpg` → lands on `gdrive-bill`; `psps rules test /photos/a.jpg` shows that rule; fill `gdrive-bill` to headroom → next photo upload falls back to most-free and the response header `X-Psps-Partition` shows the fallback.
3. `rclone sync ./dir ps:photos` then `rclone check` reports 0 differences; `rclone sync` again transfers nothing (ETag/mtime stable).
4. Upload 3 GiB via `psps cp`; kill the CLI at 40 %; run the same command → upload resumes from `nextPart`; final SHA-256 matches.
5. Overwrite a file, then `psps trash list` shows the previous content; `restore --to` recovers it; after 30 days the purge job removes it from the provider.
6. Upload the same 100 MiB file to two paths → provider holds one object; `stat` shows `refCount: 2`; delete the canonical one → object moves to the other path on the provider; both `psps ls` and the provider UI agree.
7. Set partition `r2-old` to `draining` → all its blobs migrate, shares and paths unchanged, `drained: true`; remove it.
8. Stop the server, delete the data directory, `psps index restore --from s3 …` → full namespace, rules and keys are back; `rescan` reports no differences.
9. Corrupt a file directly in a provider UI → next `metadata` scrub flags `hash-mismatch`; `psps integrity list` shows it.
10. Create a share with `--max-downloads 1` → first anonymous download succeeds with correct bytes and `Content-Disposition`; second returns `404`.
11. Revoke the Google OAuth grant in the Google account → partition goes `unreachable (authFailure)` within one health interval; reads of its files fail fast with `503 PartitionUnavailable`; other partitions unaffected; `reauth` restores it.

Scenario 11 is the one scenario no automated test can run end to end: nothing in a test can revoke a real OAuth
grant. It is verified in two halves. Its **mechanics** are covered in CI by
`tests/Psps.Server.Tests/Acceptance/Scenario11RevokedGrantTests.cs`, which makes a Drive-kinded partition's
health probe **throw** the same `StorageAuthException` that Google's `invalid_grant` maps to — the Drive
adapter's probe propagates a refused credential rather than flattening it into a health report, which is what
makes §4.3's `authFailure` rule apply on the first failed sweep instead of the third — and asserts every
clause: the background sweep flips the partition to `unreachable` with `authFailure: true` within one
`health.interval` (in `GET /v1/partitions/{id}` and in `GET /v1/status`, which is what `psps status` prints),
reads of its files answer `503 PartitionUnavailable`, a second Drive partition keeps serving reads and keeps
taking new uploads, and `reauth` + `reauth/complete` return it to `active`. The **manual procedure** against a
real Google account — the steps, and a table to record the observed timings in — is in
`docs/providers/gdrive.md` ("FS §20 scenario 11 — revoked grant").
