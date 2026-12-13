# ADR-0008: Stream-through data path with resumable multipart, no spooling

Date: 2026-09-03 · Status: accepted

## Context

Uploads could be spooled to VPS disk then forwarded, streamed straight through, or bypass the VPS via presigned provider URLs.

## Decision

All bytes stream through the proxy in bounded chunks straight into the provider's upload (single request or resumable/multipart session). The proxy never stores a whole file. The only disk use is a bounded buffer for out-of-order multipart parts (ADR-0014). Objects are written under a temporary name and moved into place on success.

## Consequences

- VPS disk stays small regardless of file sizes; memory bounded by part size × concurrency.
- Requires providers' resumable protocols to be driven incrementally (Drive 256 KiB alignment, OneDrive 320 KiB, Dropbox sequential sessions) — handled inside adapters via serialisable upload sessions.
- Presigned direct-to-provider URLs rejected for v1: only some providers support them and it would split client code paths; can be added later for S3 partitions.
