# ADR-0034: A copy source is re-read before it is opened; a missing source bucket is `NoSuchBucket`

Date: 2026-10-03 · Status: Accepted (M12) · Amends FS §14.3, DS §10.2 (M11.10 `UploadPartCopy`) and DS §8.5 step 6

## Context

S3 `UploadPartCopy` (M11.10) stats its source, checks the `x-amz-copy-source-if-*` conditions and the
range against that stat, and then hands the part to `UploadSessionService.WritePartAsync`. The session
opens the source only once it holds the upload's lock, through `DownloadService.OpenAsync(NodeInfo, …)`.
The v1 final review found three problems.

1. **The snapshot's checks were not real.** A part can wait a long time for the lock, behind another part
   of the same upload. `OpenAsync(NodeInfo, …)` said it repeated the snapshot's checks, but it only looked
   at the snapshot itself, which was taken before the wait. A source deleted, purged or overwritten in
   that time still looked live, and its old `provider_ref` was opened. On LocalFs that ref named nothing,
   so the copy failed with a provider not-found, reported as `NoSuchKey` naming the DESTINATION. On a
   provider that reuses a path, or after the path was written again, the ref could name other bytes.
   The share route (`GET /s/{token}`) uses the same overload and had the same gap, only shorter.
2. **A missing source bucket was `NoSuchKey`.** AWS answers `NoSuchBucket` for a copy whose source bucket
   does not exist, on both `CopyObject` and `UploadPartCopy`. psps answered `NoSuchKey`, which sends a
   client looking for a key in a bucket that is not there.
3. **The opener overload's doc said a refused part costs no provider read.** That is true only of a part
   refused by validation. The forward / buffer / resend decision comes after the open, so an identical
   resend reads the whole source for its MD5 comparison, and a part refused `SlowDown` for want of buffer
   budget has already opened it.

## Decision

1. **`OpenAsync(NodeInfo, …)` re-reads before it opens.** It re-reads the node by id, then the blob. The
   node must still be live and still reference the snapshot's blob, or the answer is `NotFoundException`
   and no provider call is made. The bytes are opened with the RE-READ blob's `provider_ref`, on that
   blob's partition, whose row is re-read too and must be in a state that can serve (FS §4.2). The
   snapshot's partition row is never used: its state may be as old as the snapshot, and the adapter cache
   is keyed by the row's `updated_at`, so a stale row would build an adapter from a replaced config. The same blob
   means the same size and content, so a range or condition the caller checked against the snapshot still
   holds. This applies to every caller of the overload: the S3 copy and the share route. The path
   overload resolved its node in the same call and does not re-read.
2. **Inside the copy's opener, a missing source is `NoSuchKey` naming the source.** `NotFoundException`,
   `BlobNotFoundException` and `StorageNotFoundException` all become `NoSuchKey` with `<Resource>` naming
   the source key, not the part's own key.
3. **A missing source bucket is `404 NoSuchBucket` naming that bucket, on both copy operations.**
   `S3CopySource.MissingAsync` makes the check, and only on the failure path, as `ObjectHandlers.MissingAsync`
   already does for a read: after the stat of `CopyObject` or `UploadPartCopy` fails, and inside the
   `UploadPartCopy` opener.
4. **The opener overload's doc says what is true** (point 3 of the context). The part pipeline is not
   changed: parts are forwarded and hashed strictly in order (DS §6.2), and only what happens before the
   pipeline is read differs.

## Consequences

- A copied part, and a share download, costs three more index reads (the node, the blob and the
  partition) before the provider is called. If this decision is wrong, that is the cost: three small
  primary-key reads per copied part and per share download, against a transfer that moves the whole range
  or file.
- A partition disabled or found unreachable while a copied part waits answers `503`, as it would have for
  a fresh request.
- A source deleted, purged or overwritten while its part waits reads nothing and stores nothing; the
  upload's `next_part` and part list are exactly as they were.
- A share whose file was overwritten between resolving the token and opening the bytes answers `404`
  rather than streaming the old blob. The next request resolves the new content.
- A blob migrated between the stat and the open is read from its new partition rather than failing on the
  old ref.
- `UploadLocks.ContendersFor(uploadId)` (diagnostics and tests only, like `TrackedCount`) lets a fact know
  that a part is parked behind another part of the same upload.
