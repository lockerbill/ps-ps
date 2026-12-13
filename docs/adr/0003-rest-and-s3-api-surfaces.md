# ADR-0003: First-party REST API plus an S3-compatible API

Date: 2026-09-03 · Status: accepted

## Context

Clients could use a purpose-built API, an S3-compatible surface, WebDAV, or a local FUSE/WinFsp mount.

## Decision

Ship both a REST/JSON streaming API (for the CLI and future first-party clients) and an S3-compatible API (for rclone, AWS CLI/SDKs, backup tools). No WebDAV or mount in v1.

## Consequences

- The S3 surface gives a mature client ecosystem at no client-development cost; the REST API exposes ps-ps-specific concepts (partitions, rules, trash, shares, jobs) that S3 cannot.
- Cost: SigV4 verification, aws-chunked decoding, XML protocol and multipart semantics must be implemented faithfully (DS §9.3, §10.2) and conformance-tested (IMPLEMENTATION_PLAN M5).
- WebDAV/mount deferred: they can be layered on the REST API later.
