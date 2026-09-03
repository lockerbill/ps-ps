# ADR-0002: No proxy-side encryption at rest

Date: 2026-09-03 · Status: accepted

## Context

The proxy could encrypt content and names so providers only see opaque blobs. The user is security-aware but wants files to stay readable in each provider's own UI and wants the system to be rebuildable by rescanning providers.

## Decision

Files are stored as plaintext with their real names. The proxy encrypts only its own secrets (credentials) with a master key (DS §9.1).

## Consequences

- Preserves provider-UI browsability, provider-native sharing, and rescan-based rebuild (FS §11).
- Trust in providers is accepted explicitly; a future per-volume encryption decorator adapter is possible without changing the index model, and is listed in DS §15.
- Rejected: always-encrypt (loses browsability, master-key loss = total loss); per-volume toggle (adds policy complexity to v1 for a feature not currently wanted).
