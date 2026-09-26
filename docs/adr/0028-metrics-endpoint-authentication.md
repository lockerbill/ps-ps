# ADR-0028: `/metrics` needs an `ro` key unless `metrics.allowAnonymous` is set

Date: 2026-09-27 · Status: Accepted (M11)

## Context

DS §13 names seven Prometheus families and FS §19 asks for `/metrics` in Prometheus format, but neither says
who may read it. The usual Prometheus convention is an unauthenticated endpoint on a private port. ps-ps has
one listener (FS §18 `server.listen`) that also serves the REST API, the S3 API and public share links, and
the Compose stack (M11.5) exposes it to the internet through Caddy.

What the metrics say is operator data: every partition's name (often an account name, `gdrive-bill`), how
much free space it has, how much traffic each one carries, which provider kinds are configured, and how
often each one fails or throttles. That is a map of where the user's files are and which account is nearly
full or failing — not something an anonymous caller should get, and more than the anonymous share route
deliberately tells anyone (FS §10 strips the partition name even from a share's `503`).

Prometheus scrapes with a bearer token natively (`authorization: { type: Bearer, credentials: … }`, formerly
`bearer_token`), so requiring a key costs a scraper one config line.

## Decision

1. `GET /metrics` is authorized by its own policy: any API key of scope `ro` or above, or anyone when
   `metrics.allowAnonymous` is `true` (default `false`, FS §18). A request without a key otherwise gets the
   same `401` envelope as any other REST route. An S3 credential does not work here, exactly as it does not
   work on any REST route.
2. `metrics.allowAnonymous` is start-time configuration (environment `PSPS_METRICS__ALLOWANONYMOUS`,
   `appsettings.json`), not a runtime-tunable: opening an endpoint to the world should not be one
   `PATCH /v1/config` away from any admin key, and the settings catalog's tunables are operational knobs, not
   access control.
3. Only `GET` is mapped. `metrics` stays a reserved volume name (ADR-0010), so every other method on
   `/metrics` is an S3 request for a bucket the rules refuse.
4. No label ever carries a user path, an object key, a share token or a query string: request labels are the
   route template or the S3 operation name. With that rule, the one thing the key protects is operator
   metadata — never user data.
5. Defence in depth stays: the Caddyfile answers `/metrics` with `404` at the proxy unless
   `PSPS_EXPOSE_METRICS` is set (M11.5), so an internet-facing deployment exposes nothing unless the operator
   asks for it, and then still only to a key holder.

## Consequences

- A Prometheus scrape config needs an `ro` API key (`psps auth key create --name prometheus --scope ro`, FS §12.1) in its
  `authorization` block; `deploy/README.md` has the snippet. Rotating that key is the same as rotating any
  other.
- A scraper on the Compose network that talks plain HTTP to `psps:8080` is still subject to FS §12.4's
  transport rule (refused unless its address is a trusted proxy); scraping through Caddy over HTTPS is the
  documented path.
- An operator who runs ps-ps on a private network and wants the conventional unauthenticated scrape sets
  `metrics.allowAnonymous=true`, knowing that anyone who can reach the port can read partition names and
  sizes.
