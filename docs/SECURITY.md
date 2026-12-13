# Security

ps-ps is a single-user storage proxy: one operator, their own cloud accounts, one server. This page is the
short version of its threat model: what the server protects, what it deliberately does not, and how to
report a problem. The detail lives in `FUNCTIONAL_SPEC.md` §10, §12 and §18 and `DESIGN_SPEC.md` §9.

## Reporting a vulnerability

Please do **not** open a public issue. Use GitHub's private vulnerability reporting on this repository
(**Security** tab, **Report a vulnerability**). Include the version (`psps --version`), what you did, what
happened, and whether a provider account or a share link was involved. The aim is to answer within a week.
A confirmed issue is fixed on `main` and noted in the release notes of the next tagged release.

Only the latest release is supported.

## What the server is trusted with

- **Provider credentials.** S3 keys, OAuth refresh tokens and client secrets for every partition.
- **The index.** Every path, size and hash of every file, plus share links, API key hashes and S3
  credentials.
- **The data path.** Every byte uploaded or downloaded passes through the server. Files are stored as-is on
  the providers (ADR-0002, ADR-0009). They are **not** encrypted by ps-ps.

## Actors

| Actor | Can | Cannot (by design) |
|---|---|---|
| Operator (`admin` API key) | Everything: partitions, keys, rules, permanent delete, config. | Read a stored provider secret back through the API. |
| `rw` / `ro` API key, S3 credential | Its scope (FS §12.1, §12.2). S3 credentials never get `admin`. | Manage partitions, keys or config. |
| Share link holder | Download that one file while the link is valid, with the password if one is set. | List anything, learn which partition holds the file, or tell an expired link from one that never existed. |
| Anyone on the network | Reach `/healthz`, `/readyz`, `/s/{token}` and the S3 error path. | Anything else without a key. `/metrics` needs an API key (any scope) unless `metrics.allowAnonymous` is on. |
| Someone with a copy of an index snapshot | See the directory tree and file hashes. | Use the provider secrets inside it without `master.key`. |

## What is protected, and how

- **Secrets at rest.** Every provider secret and every S3 credential secret is encrypted with AES-256-GCM
  under `master.key` (DS §9.1). API keys and share tokens are kept only as SHA-256 hashes, so a lost key or
  link can be revoked and replaced but never recovered.
- **Secrets never returned.** The API redacts every secret field (`***`). An API key, an S3 secret and a
  share URL are shown exactly once, in the response that creates them.
- **Secrets never logged.** A Serilog enricher masks any log property named like `secret`, `token`, `key`,
  `authorization`, `password`, `passphrase` or `credential`, at every depth. A second enricher strips share
  tokens and presigned-URL signatures from request paths. `SecretsNeverLoggedTests` checks this end to end
  with canary values.
- **Authentication.** API keys are compared in constant time. S3 requests are verified with SigV4,
  including chunk signatures, with a 15-minute clock-skew limit.
- **Share links.** Rate-limited per client IP and per token. After 10 wrong passwords a share locks for
  15 minutes. Every share response carries `Content-Security-Policy: sandbox`,
  `Content-Disposition: attachment` and `X-Content-Type-Options: nosniff`, so a shared file is downloaded
  rather than rendered, whatever the status.
- **Response headers.** Every response carries `X-Content-Type-Options: nosniff` and
  `Referrer-Policy: no-referrer`. JSON error responses carry `Cache-Control: no-store`. No `Server: Kestrel`
  banner.
- **Transport.** The server speaks plain HTTP and must sit behind a TLS proxy (Caddy in `deploy/`, which also
  sends HSTS). Plain HTTP from any peer that is not loopback and not in `server.trustedProxies` is refused
  unless `server.allowInsecure` is set. `X-Forwarded-*` is honoured only from `server.trustedProxies`; that
  list is read at startup, so changing it needs a restart.
- **Deletes.** Deletes and overwrites go to trash. Only the paths listed in FS §7 can remove a provider
  object; rescan and scrub never delete anything.
- **Input.** Every path is validated before any index or provider call. JSON bodies are capped at 1 MiB.
- **Supply chain.** CI runs `dotnet list package --vulnerable --include-transitive`, Semgrep (`p/csharp`,
  `p/secrets`) and, on pull requests, GitHub's dependency review. Any finding fails the build. Semgrep parses C# primary constructors only partly, so a rule can miss a
  parameter that is captured that way; code review covers those.

## What is not protected

- **The providers.** Files are stored as plain files on each provider. Anyone with access to a provider
  account can read them, and the provider itself can too. If you need encryption at rest, encrypt before
  uploading or use a provider-side feature.
- **`master.key` and the data directory.** Whoever can read the data directory and `master.key` (or
  `PSPS_MASTER_KEY`) can decrypt every provider secret. Protect the host. Losing `master.key` loses the
  index's secrets; there is no re-keying (DS §9.1).
- **A compromised host or container.** Secrets are decrypted in memory to use them.
- **A misconfigured proxy.** If `server.trustedProxies` is left empty behind a proxy, the per-IP share limit
  becomes one shared budget (the server logs a warning). If `server.allowInsecure` is set on a public
  interface, API keys travel in the clear.
- **Share links in transit to their recipient.** A share URL is a bearer credential. Anyone who gets it can
  download the file until it expires, is revoked or runs out of downloads. Use a password and a short
  expiry for anything sensitive.
- **Denial of service.** Only the share route is rate-limited. The authenticated API assumes a trusted
  operator.
- **Multiple users.** There is one operator. Scopes limit what a key can do, not whose files it can see.

## Known findings

As of 2026-09-27, `dotnet list package --vulnerable --include-transitive` reports no vulnerable package in
any project, direct or transitive. A finding that cannot be fixed by raising a pin in
`Directory.Packages.props` is recorded here, with the advisory, why it does not apply or cannot be fixed yet,
and when it will be looked at again.
