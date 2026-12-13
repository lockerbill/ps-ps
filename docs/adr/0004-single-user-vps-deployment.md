# ADR-0004: Single-user deployment on a public-HTTPS VPS

Date: 2026-09-03 · Status: accepted

## Context

Options: home server behind VPN, cloud VPS with public HTTPS, local daemon on the desktop, or multi-user from day one.

## Decision

One container on a cloud VPS behind a TLS-terminating reverse proxy (Caddy). Exactly one user; API keys and S3 credentials distinguish clients, not people.

## Consequences

- Reachable from anywhere, including third-party S3 tools on any device.
- Requires real auth hardening (ADR-0012), rate limiting on the anonymous share endpoint, and an index backup story (ADR-0007) because the VPS disk is not trusted long-term.
- Multi-user rejected for v1; scopes on credentials leave room to add users later.
