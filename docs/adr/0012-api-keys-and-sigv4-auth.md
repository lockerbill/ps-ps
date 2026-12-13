# ADR-0012: Static API keys for REST, SigV4 access-key pairs for S3, TLS at the reverse proxy

Date: 2026-09-03 · Status: accepted

## Context

Auth options: static keys; OIDC login for a browser client; passkeys; VPN-only network boundary.

## Decision

REST uses bearer API keys (hashed at rest, one scope each: ro/rw/admin). The S3 surface uses access key id + secret with full AWS SigV4 verification (header and presigned), secrets stored encrypted. TLS is terminated by Caddy in front of the container; forwarded headers trusted only from configured proxies.

## Consequences

- Adequate for a single user with no browser client in v1; every S3 tool works unchanged.
- SigV4 requires recoverable secrets (encrypted, not hashed) — hence the master key (DS §9.1).
- OIDC/passkeys can be added for a future web UI without changing key-based machine auth.
