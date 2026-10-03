# ADR-0027: Compose profiles pick the server service; seeding creates and never edits

Date: 2026-09-27 · Status: Accepted (M11)

## Context

DS §12 describes one `docker-compose.yml` with `psps` and `caddy`, "plus a `dev` profile with `minio` and
two `localfs` volumes pre-registered via `PSPS_SEED_PARTITIONS`". Building it ran into four facts:

- A Compose profile can add services, but it cannot give an existing service extra environment variables
  or dependencies. The dev server needs `PSPS_SEED_PARTITIONS` (naming a MinIO that only exists in the dev
  profile) and has to wait for the bucket to exist; the production server must have neither. A seed that
  names an absent MinIO fails startup (FS §18), so "the production service with the dev seed" is not an
  option either.
- `PSPS_SEED_PARTITIONS` stays set for the life of the container, so every restart replays it. FS §18 said
  "on first start", which a restart cannot know it is not.
- `minio/minio` and `minio/mc` are no longer published on Docker Hub; a fresh machine or a CI runner cannot
  pull them.
- Docker hands out dynamic addresses from the bottom of a subnet, so a container started before Caddy can
  take the fixed address `server.trustedProxies` names (this happened on the first local run: MinIO got
  `172.30.0.2`).

## Decision

1. **Two server services, one per profile.** `psps` (profile `prod`: volume `psps-data`, no published port)
   and `psps-dev` (profile `dev`: its own volume `psps-dev-data`, the seed, `depends_on: minio-init`, and a
   loopback-only `127.0.0.1:8080` with `server.allowInsecure=true` for host tooling). Both share one YAML
   anchor for image and healthcheck, and both carry the network alias `psps`, so the Caddyfile has one
   upstream. Only `psps-dev` carries `build:` (amended in the M11 final-review fix wave): with it on the
   shared anchor, a failed image pull from the release bundle, which ships no Dockerfile, fell back to a
   build and surfaced as "failed to read dockerfile". `deploy/.env.example` sets `COMPOSE_PROFILES=prod`, so the runbook's plain
   `docker compose up -d` starts production; `--profile dev` on the command line overrides it (verified).
   Separate data volumes mean a dev stack never opens a production index.
2. **Seeding creates and never edits.** On every start, each seed whose `name` is not already a partition is
   created through `PartitionService.AddAsync`; an existing name is skipped with one Information line, even if
   its config changed. A seed the create refuses fails startup, naming the seed. FS §18 now says so.
3. **MinIO from `pgsty/minio` and `pgsty/mc`**, the community build of the same server and client, pinned to
   release tags and overridable with `PSPS_DEV_MINIO_IMAGE` / `PSPS_DEV_MC_IMAGE`. Amended (M12.7): pinned
   by `tag@sha256:` digest, not by release tag alone, so a re-pushed tag cannot change what the dev profile runs.
4. **Dynamic addresses confined to the upper half of `psps-net`** (`ip_range 172.30.0.128/25`), Caddy fixed
   at `172.30.0.2` in the lower half; the same for IPv6 (fix round 1): `psps-net` is dual stack with the ULA
   `fd7e:5d1a:9c3b::/64`, dynamic addresses in `fd7e:5d1a:9c3b:0:8000::/65`, Caddy fixed at
   `fd7e:5d1a:9c3b::2` and listed as `server.trustedProxies[1]`. Without IPv6 on the network, Docker hands
   inbound IPv6 on the published ports to Caddy from the gateway, so every IPv6 client shared one per-IP
   share budget. This sets the floor at Docker Engine 27.0 (ip6tables NAT by default); lines marked
   `# IPv6` drop out for hosts that cannot create IPv6 networks. Subnets, ranges, proxy addresses and
   Caddy's host ports are all overridable from `.env`.

The two LocalFs partitions are directories inside the dev data volume (`/data/local-a`, `/data/local-b`)
rather than volumes of their own: they are dev fixtures, and one volume is one `down -v`.

## Consequences

- A production operator must keep `COMPOSE_PROFILES=prod` in `.env` (or pass `--profile prod`); without it
  `docker compose up` starts only Caddy, which answers `502`. The runbook says so at the step that copies
  `.env.example`.
- Editing a seed in the Compose file does not change an existing dev partition; `PATCH` it, or `down -v`.
- The dev profile depends on a community image namespace. If it goes away, the override variables are the
  way out without editing the Compose file.
