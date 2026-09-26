# Architecture Decision Records

Decisions from the design interview of 2026-09-03. Add new ADRs with the next number; never edit an accepted ADR's decision — supersede it.

- [ADR-0001: Single virtual namespace with proxy-decided placement](0001-single-virtual-namespace-with-proxy-placement.md)
- [ADR-0002: No proxy-side encryption at rest](0002-no-encryption-at-rest.md)
- [ADR-0003: First-party REST API plus an S3-compatible API](0003-rest-and-s3-api-surfaces.md)
- [ADR-0004: Single-user deployment on a public-HTTPS VPS](0004-single-user-vps-deployment.md)
- [ADR-0005: Implementation stack: .NET 10 / ASP.NET Core minimal APIs](0005-dotnet-10.md)
- [ADR-0006: Rule-based placement with most-free-space fallback](0006-rule-based-placement-with-fallback.md)
- [ADR-0007: SQLite index on the VPS, snapshotted to providers, rebuildable by rescan](0007-sqlite-index-with-provider-snapshots.md)
- [ADR-0008: Stream-through data path with resumable multipart, no spooling](0008-stream-through-data-path.md)
- [ADR-0009: Provider layout mirrors the virtual tree under a ps-ps/ root](0009-provider-layout-mirrors-virtual-tree.md)
- [ADR-0010: Top-level virtual folders map to S3 buckets](0010-top-level-folders-are-s3-buckets.md)
- [ADR-0011: Overwrite is last-write-wins; previous content goes to trash; no version history](0011-overwrite-to-trash-no-versions.md)
- [ADR-0012: Static API keys for REST, SigV4 access-key pairs for S3, TLS at the reverse proxy](0012-api-keys-and-sigv4-auth.md)
- [ADR-0013: Content-hash dedup by reference with a canonical physical copy](0013-reference-dedup-with-canonical-copy.md)
- [ADR-0014: Bounded disk buffer for out-of-order multipart parts](0014-bounded-part-buffer-for-out-of-order-multipart.md)
- [ADR-0015: ICU globalization is required because NFC normalisation needs it](0015-icu-required-for-nfc-normalisation.md)
- [ADR-0016: Adapters report which hash a provider hash is](0016-provider-hash-kind-on-adapter-results.md)
- [ADR-0017: A crash between forwarding a part and committing its row ends the upload session](0017-crash-window-between-part-forward-and-index-commit.md) — superseded in M4 by `IUploadSession.RewindAsync`
- [ADR-0018: The S3 adapter represents a folder with an empty marker object](0018-s3-folder-markers.md)
- [ADR-0019: Force-removing a partition keeps its trash rows trashed](0019-force-removed-partition-keeps-trash-rows.md)
- [ADR-0020: The server runs both halves of an OAuth flow; the CLI only relays the code](0020-server-mediated-oauth.md)
- [ADR-0021: The Drive adapter clears the destination name before a move or a copy](0021-gdrive-move-copy-clear-destination.md)
- [ADR-0022: OneDrive and Dropbox authenticate with PKCE; the verifier is an opaque, server-only `OAuthStart.FlowState`](0022-pkce-for-public-oauth-clients.md)
- [ADR-0023: A provider that needs a declared upload size is a placement filter, not a prepare failure](0023-declared-upload-size-is-a-placement-filter.md)
- [ADR-0025: Case-only collisions answer `409` from Core, before any provider call](0025-case-only-collisions-answer-409.md)
- [ADR-0026: Rotated refresh tokens are written back without moving `updated_at`](0026-rotated-refresh-tokens-are-written-back.md)
