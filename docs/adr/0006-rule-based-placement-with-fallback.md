# ADR-0006: Rule-based placement with most-free-space fallback

Date: 2026-09-03 · Status: accepted

## Context

Placement strategies considered: most-free-space only; fill-one-then-next; explicit per-upload choice; ordered rules with fallback.

## Decision

An ordered list of user-editable rules matching path prefix/glob, extension and size to a preference list of partitions or tags, falling back to most-free-space; an explicit per-request override header is also honoured. Full algorithm in FS §5.4.

## Consequences

- Gives locality control (photos on Drive, backups on B2) without forcing a decision on every upload.
- Requires reservations and headroom to avoid over-committing partitions, and defines fallback on quota/unavailability errors.
- 'rules' rebalance mode (FS §9) re-homes existing files when rules change, keeping rules meaningful over time.
