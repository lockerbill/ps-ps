# Deploying ps-ps on a VPS

This is the reference deployment (FS §12.4, DS §12): the ps-ps container behind [Caddy](https://caddyserver.com),
which gets and renews a TLS certificate for your domain by itself. ps-ps publishes no port of its own; Caddy
is the only way in, and the only address ps-ps trusts `X-Forwarded-*` headers from. The whole walkthrough is
meant to take about 15 minutes.

The files in this directory:

| File | What it is |
|---|---|
| `docker-compose.yml` | The `psps` server and `caddy`, plus a `dev` profile (MinIO and seeded partitions) |
| `Caddyfile` | TLS, streaming reverse proxy to `psps:8080`, `/metrics` closed, optional wildcard S3 block |
| `.env.example` | Every setting the Compose file reads; copy it to `.env` |

## 1. Prerequisites (2 min)

- A VPS with a public IPv4 (and optionally IPv6) address, 1 GB of RAM or more, and ports **80** and **443**
  open to the internet. Caddy needs both to obtain its certificate.
- Docker Engine **27.0 or later** with the Compose plugin (`docker version` and `docker compose version`).
  27.0 is the floor because the Compose file gives the Caddy network IPv6, and 27.0 is the first engine that
  NATs IPv6 through ip6tables by default, which is what lets Caddy see an IPv6 client's real address. On
  Debian or Ubuntu: `curl -fsSL https://get.docker.com | sh`. (No IPv6, or an older engine: see
  [Hosts without IPv6](#hosts-without-ipv6).)
- A domain name you control, for example `psps.example.com`.
- On your own machine: the `psps` CLI from the release page (or `dotnet run --project src/Psps.Cli --` from a
  checkout), and optionally rclone.

## 2. DNS (1 min, plus propagation)

Create an `A` record for `psps.example.com` pointing at the VPS's IPv4 address, and an `AAAA` record for
its IPv6 address if it has one and Docker can create IPv6 networks (step 5 tells you; if it cannot, follow
[Hosts without IPv6](#hosts-without-ipv6) and publish no `AAAA`). Check the record before going on, because
Caddy's first certificate request fails if the name does not resolve to this host yet:

```
dig +short psps.example.com
```

## 3. Get the deploy files (1 min)

Either clone the repository:

```
git clone <this repository's URL> ps-ps
cd ps-ps/deploy
```

or download the deploy bundle from the release page (`deploy-<version>.tar.gz`: this README,
`docker-compose.yml`, `Caddyfile` and `.env.example`), unpack it and `cd` into it. Everything below runs from
that directory. Either way the server image is pulled from `ghcr.io`; nothing is built on the VPS.

## 4. Configure (3 min)

```
cp .env.example .env
chmod 600 .env
```

Edit `.env` and set:

- `PSPS_PUBLIC_HOST` — your domain, for example `psps.example.com`.
- `PSPS_BOOTSTRAP_ADMIN_KEY` — the first admin API key. ps-ps creates it on the first start only, and
  ignores the variable once any key exists. Its shape is `psps_<8 letters or digits>_<43 base64url
  characters>` (the 43 characters are 32 random bytes, base64url without padding). Generate one with:

  ```
  echo "psps_$(openssl rand -base64 32 | tr -dc 'A-Za-z0-9' | head -c 8)_$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
  ```

  Store the key in your password manager. Once the server has started once, you can delete the value from
  `.env`.

Leave `COMPOSE_PROFILES=prod`: it is what makes a plain `docker compose up` run the production server
service. The other settings are optional and explained in the file.

`.env` holds your admin key, which is why `chmod 600` leaves it readable by your user alone. It is in
`.gitignore`; do not commit it.

## 5. Start (2 min)

```
docker compose up -d
docker compose ps
```

Both `psps` and `caddy` should reach `healthy` within a minute. If `up` fails while creating
`psps_psps-net` with an IPv6 error (no IPv6 in the kernel, an engine older than 27.0, or no free IPv6 pool),
follow [Hosts without IPv6](#hosts-without-ipv6). The first start pulls the image, creates
`master.key` and the index in the `psps-data` volume, and creates your admin key. Caddy requests the
certificate as soon as it starts; `docker compose logs caddy` shows the outcome.

## 6. Verify (1 min)

```
curl https://psps.example.com/healthz
# {"status":"ok"}

psps --server https://psps.example.com --key psps_... status
```

To avoid repeating `--server` and `--key`, set `PSPS_SERVER` and `PSPS_API_KEY` in your shell, or save a
profile with `psps profile`.

## 7. First partition, an S3 credential and an rclone remote (5 min)

Add a storage account. An S3-compatible bucket (Cloudflare R2, Backblaze B2, AWS, …) is the quickest; see
`docs/providers/s3.md` for each provider's endpoint and `docs/providers/README.md` for Google Drive,
OneDrive and Dropbox (which open a browser for consent):

```
export PSPS_S3_SECRET_KEY=<secret>     # --secret-key's default, which keeps the secret out of shell history
psps partition add s3 --name r2-1 --endpoint https://<account>.r2.cloudflarestorage.com --region auto \
  --bucket my-bucket --access-key <id> --capacity 10GiB
psps partition list
```

Create an S3 credential for your tools. The secret is printed once:

```
psps auth s3 create --name rclone --scope rw
```

Point rclone at ps-ps (`rclone config`, or add this to `~/.config/rclone/rclone.conf`):

```
[psps]
type = s3
provider = Other
endpoint = https://psps.example.com
access_key_id = PSPS...
secret_access_key = ...
region = us-east-1
force_path_style = true
```

```
rclone mkdir psps:photos
rclone copy ~/Pictures psps:photos --progress
rclone lsd psps:
```

Top-level folders are S3 buckets and follow bucket-name rules (lower case, 3–63 characters). See
`docs/s3-api.md` for the AWS CLI and Cyberduck.

## Volumes: what lives where

| Volume | Mounted at | Contents | Back up? |
|---|---|---|---|
| `psps-data` | `/data` in `psps` | `psps.db` (the index: the virtual tree, partitions, keys, jobs), `master.key`, the multipart part buffer | **`master.key`: yes, once, off the host.** The index: ps-ps snapshots it itself (below). |
| `caddy-data` | `/data` in `caddy` | Certificates and the ACME account | No; Caddy gets new ones. |
| `caddy-config` | `/config` in `caddy` | Caddy's autosaved config | No. |

Your files themselves are not in any volume: they are on the providers, stored as-is under `ps-ps/`.

## Back up `master.key` (do this now)

Every provider credential in the index (S3 secrets, OAuth refresh tokens) is encrypted with `master.key`
(DS §9.1), and the index records the key's fingerprint. **Without the original key, the server will not
start**: with the file gone it generates a new key, the fingerprint no longer matches, and startup fails with
`master key does not match the index`. There is no way to re-key an existing index, so the index is lost
with the key: every partition, API key, S3 credential, share, trash entry and job in it.

What survives is your files, because they are stored as-is on the providers under `ps-ps/`. Recovering
without the key means starting over: move the old `psps.db` (with its `-wal` and `-shm` files) out of the data volume, start with an empty
index, re-add every partition with its credentials (a partition whose root already holds files is imported
by a rescan, FS §4.4), and create new keys, S3 credentials and shares.

Copy it off the host, into your password manager or an offline location:

```
docker compose cp psps:/data/master.key ./master.key
# move ./master.key somewhere safe, then:
rm ./master.key
```

To run with a key you already have (a restore on a new host), set `PSPS_MASTER_KEY` to its contents instead;
see FS §18.

Index snapshots are **not** a substitute. ps-ps writes daily `index snapshot`s to a partition (FS §11,
`psps index list`), and they are what you restore the namespace from, but they carry the same fingerprint and
the secrets **encrypted with this key**: a restore under any other key is refused.

## Upgrades

```
docker compose pull
docker compose up -d
```

Index migrations run on start. To upgrade deliberately, pin `PSPS_VERSION` in `.env` to a release number and
change it when you choose. Take an index snapshot first if you want an easy way back:
`psps index snapshot`.

## Optional: virtual-hosted S3 (wildcard DNS)

Path-style S3 (`https://psps.example.com/<bucket>/<key>`) works with the setup above and is what rclone,
the AWS CLI and most SDKs use when told to. If a client insists on virtual-hosted style
(`https://<bucket>.psps.example.com/<key>`):

1. Add a wildcard DNS record `*.psps.example.com` pointing at the VPS.
2. A wildcard certificate needs the ACME **DNS** challenge, which needs a Caddy build with your DNS
   provider's module (the stock `caddy:2` image has none). Build one (`xcaddy build --with
   github.com/caddy-dns/<provider>`), point the `caddy` service's `image` at it, and pass the provider's API
   token into the container.
3. Uncomment the wildcard block at the end of `Caddyfile`.
4. Set `PSPS_S3_VIRTUAL_HOST_BASE=psps.example.com` in `.env`, then `docker compose up -d`.

## Hosts without IPv6

`psps-net` is dual stack so that an IPv6 client reaches Caddy as itself. If the host cannot create an IPv6
Docker network (no IPv6 in the kernel, Docker Engine older than 27.0, or no free IPv6 address pool), run
IPv4 only:

1. Delete the `AAAA` record for `PSPS_PUBLIC_HOST` (and for the wildcard, if you added one).
2. Delete every line of `docker-compose.yml` marked `# IPv6`: `enable_ipv6`, the IPv6 `subnet`/`ip_range`
   pair, Caddy's `ipv6_address` and `PSPS_SERVER__TRUSTEDPROXIES__1`.
   (`grep -v '# IPv6' docker-compose.yml > docker-compose.v4.yml` and `-f docker-compose.v4.yml` does the
   same without editing the file.)
3. `docker compose up -d`.

Clients then reach ps-ps over IPv4 only, which costs nothing else. **Do not keep the `AAAA` record with an
IPv4-only network**: Docker still accepts IPv6 on the published ports, but hands those connections to Caddy
from the network's gateway address, so every IPv6 client looks like one address to ps-ps and they all share a
single share rate-limit budget (`share.rateLimitPerMinute`, FS §10), where one of them can lock out the rest.

## Metrics

Caddy answers `/metrics` with `404` itself unless `PSPS_EXPOSE_METRICS` is set to any non-empty value in
`.env`; leave it unset unless a Prometheus outside this host needs to scrape ps-ps.

Even when Caddy lets it through, ps-ps itself answers `/metrics` only to an API key of `ro` scope or above
(ADR-0028): partition names and free space are operator data. Create one for the scraper on the server host
(`docker compose exec psps dotnet psps.dll auth key create --name prometheus --scope ro --data-dir /data`,
or `psps auth key create --name prometheus --scope ro` with an existing admin key from anywhere) and give it to Prometheus as a bearer token:

```yaml
scrape_configs:
  - job_name: psps
    scheme: https
    metrics_path: /metrics
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/psps-ro.key   # the psps_… token, alone on one line
    static_configs:
      - targets: ["psps.example.com"]                 # your PSPS_PUBLIC_HOST
```

(`credentials: psps_…` inline works too; Prometheus before 2.26 calls it `bearer_token` /
`bearer_token_file`.) Scraping `psps:8080` directly from a container on `psps-net` is plain HTTP from an
address that is not a trusted proxy, which ps-ps refuses (FS §12.4) — go through Caddy as above. On a private
network where an unauthenticated scrape is what you want, set `PSPS_METRICS__ALLOWANONYMOUS=true` on the
server service instead; anyone who can reach the port can then read the metrics.

## Development: the `dev` profile

From the repository root, with nothing configured:

```
docker compose -f deploy/docker-compose.yml --profile dev up -d --build --wait
```

This builds the image from your checkout and starts:

- `psps-dev` — the server, with its own `psps-dev-data` volume (it never touches a production index), also
  published on `http://localhost:8080` (loopback only, plain HTTP allowed for this profile alone);
- `caddy` on `https://localhost` with a certificate from Caddy's internal CA (use `curl -k`, or trust the
  root in `caddy-data`);
- `minio` with the bucket `psps-dev` (created by the one-shot `minio-init`; console on port 9001 inside
  psps-net);
- three partitions created by `PSPS_SEED_PARTITIONS` (FS §18): `local-a` and `local-b` (LocalFs under
  `/data`, 5 GiB each) and `minio` (S3 on MinIO). A restart finds them by name and changes nothing.

MinIO's credentials are the dev defaults `minioadmin`/`minioadmin`: throwaway values, visible to anyone who
can run `docker inspect`. Never use this profile on a reachable host. If you override them with
`PSPS_DEV_MINIO_USER` / `PSPS_DEV_MINIO_PASSWORD`, keep `"` and `\` out of them: the seed JSON is built by
splicing them in as plain text.

MinIO comes from `pgsty/minio` and `pgsty/mc`, the community builds, because `minio/minio` and `minio/mc` are
no longer published on Docker Hub. Both are pinned by tag and digest:

- `pgsty/minio:RELEASE.2026-08-04T00-00-00Z@sha256:b6bfe7239bfc83fb90d31612d9704d86039dd714f7904b3f1ad68f211e602372`
- `pgsty/mc:RELEASE.2026-09-16T00-00-00Z@sha256:cfc83108c3abb371f8fb84d99c1fdc88f8c237e022409b0081fb7c0a3be634dd`

Override them with `PSPS_DEV_MINIO_IMAGE` and `PSPS_DEV_MC_IMAGE` (a full image reference each).

Caddy does not send HSTS on `localhost`, `127.0.0.1` or `::1`, so the dev profile never makes a browser pin
https for them.

The dev profile has no admin key until you give it one. Either export `PSPS_BOOTSTRAP_ADMIN_KEY` before the
first `up`, or mint one against the running server's data directory:

```
docker compose -f deploy/docker-compose.yml --profile dev exec psps-dev \
  dotnet psps.dll auth key create --name dev --scope admin --data-dir /data
psps --server http://localhost:8080 --key psps_... partition list
```

If ports 80/443 are taken on your machine, set `PSPS_HTTP_PORT` and `PSPS_HTTPS_PORT` (for example 8081 and
8443). Tear everything down, volumes included, with
`docker compose -f deploy/docker-compose.yml --profile dev down -v`. OneDrive and Dropbox partitions are added
by hand against the running dev server; see `docs/providers/README.md`.

## Timing

Wall-clock times for this walkthrough, to be filled in from a run on a real VPS:

| Step | Target | Measured |
|---|---|---|
| 1. Prerequisites (Docker already installed) | 2 min | |
| 2. DNS record (excluding propagation) | 1 min | |
| 3. Get the deploy files | 1 min | |
| 4. Configure `.env` | 3 min | |
| 5. `docker compose up -d` to both healthy | 2 min | |
| 6. Verify | 1 min | |
| 7. Partition, S3 credential, rclone remote | 5 min | |
| **Total** | **15 min** | |

Measured locally (Windows 11, Docker 29.7.2, Compose v5.4.0) for the dev profile: a cold image build takes
33 s; `up -d --build --wait` with the image built takes 8–10 s; the full CI smoke (up, health through Caddy,
seeded partitions listed, 3 MB PUT/GET through MinIO, `/metrics` 404, restart, same partitions) takes 16 s.
