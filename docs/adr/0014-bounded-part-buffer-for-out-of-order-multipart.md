# ADR-0014: Bounded disk buffer for out-of-order multipart parts

Date: 2026-09-03 · Status: accepted

## Context

S3 clients (rclone, AWS SDKs) upload multipart parts concurrently and out of order, but Google Drive, OneDrive and Dropbox resumable sessions require strictly sequential bytes. Options: require sequential parts (breaks default client concurrency), spool whole uploads (violates ADR-0008), or buffer only the out-of-order parts up to a budget.

## Decision

Parts are forwarded to the provider — and fed to the incremental SHA-256/MD5 — strictly in order for every adapter, because the full-content hash is the blob's identity and cannot be assembled from out-of-order parts. Out-of-order parts are written to a disk buffer under `<dataDir>/partbuf/` up to `upload.partBufferBytes` (default 1 GiB) and forwarded as the gap closes. Beyond the budget the proxy answers `SlowDown` (S3) or `PartOutOfOrder` (REST) so clients back off.

## Consequences

- Keeps default rclone/aws-cli behaviour working against every provider while bounding disk use.
- Budget is configurable down to 0 for tiny VPS disks (then S3 clients need concurrency 1).
- Buffer state is persisted so restarts do not leak or lose parts.
