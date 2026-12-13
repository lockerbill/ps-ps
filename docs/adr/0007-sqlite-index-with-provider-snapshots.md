# ADR-0007: SQLite index on the VPS, snapshotted to providers, rebuildable by rescan

Date: 2026-09-03 · Status: accepted

## Context

The namespace needs an index because placement is proxy-decided (ADR-0001). Options: SQLite file; PostgreSQL; no index (derive from providers with caching).

## Decision

A single SQLite database (WAL) in the data directory is the source of truth for the namespace. It is snapshotted (VACUUM INTO + gzip) to one or more partitions on a schedule, and can be reconciled or rebuilt by rescanning providers because files are stored as-is (ADR-0002, ADR-0009).

## Consequences

- Zero-ops for a single user; fast listing; consistent online backups.
- Snapshots include encrypted secrets, so the master key must be backed up separately (deploy docs).
- Rescan recovers canonical files, folders and trash; dedup references, shares, rules and keys come only from snapshots (see ADR-0013).
- Rejected: PostgreSQL (operational weight for one user); no index (slow listings, weak move semantics, cross-account consistency hard).
