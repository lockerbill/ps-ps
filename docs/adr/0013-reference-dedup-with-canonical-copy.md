# ADR-0013: Content-hash dedup by reference with a canonical physical copy

Date: 2026-09-03 · Status: accepted

## Context

Dedup was requested. With the mirror layout (ADR-0009) a blob can physically exist at only one path, but several virtual paths may reference it.

## Decision

Blobs are identified by (SHA-256, size). The first node is canonical and owns the physical object at its path; further nodes are index-only references. When the canonical node is deleted or trashed while live references remain, the object is physically moved to the next reference's path so the mirror invariant keeps holding for the canonical node; when only trashed references remain, one of them "holds" the object in its trash slot and the object is deleted only when the last reference is purged. `dedup.mode: off` disables all of this.

## Consequences

- Saves storage for duplicate content while keeping one browsable copy per blob.
- Trade-off accepted: non-canonical references are recoverable only from index snapshots, not from rescan. Documented in FS §8.1.
- Dedup saves storage, not bandwidth (the upload still transits the proxy) except when the client uses `POST /v1/files/link` with a known hash.
