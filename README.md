# ps-ps

**Personal Storage Proxy Server** (binary `psps`). Presents many cloud storage accounts — Google Drive,
OneDrive, Dropbox, S3, a local disk — as one storage. Each account is a *partition*; the proxy decides where
each file lives and keeps one virtual tree across all of them. Single user, .NET 10, one container, a REST
API and an S3-compatible API.

## Documentation

- [`docs/providers/README.md`](docs/providers/README.md) — the provider matrix (capabilities, hash kind,
  upload limits, quota source) and setup docs for each of Google Drive, OneDrive, Dropbox, S3-compatible
  buckets and a local disk.
- [`docs/s3-api.md`](docs/s3-api.md) — using ps-ps as an S3 endpoint: pointing rclone, the AWS CLI and
  Cyberduck at it, credentials, addressing, what is supported and what is not.
- [`docs/openapi/v1.json`](docs/openapi/v1.json) — the REST API as an OpenAPI 3 document (also served at
  `/openapi/v1.json`), for a client generator or for reading by hand.
- [`docs/ACCEPTANCE.md`](docs/ACCEPTANCE.md) — FS §20's acceptance scenarios, mapped to the automated tests
  that run each one and what stays a manual procedure.
- [`docs/SECURITY.md`](docs/SECURITY.md) — the threat model: what the server protects, what it deliberately
  does not, and how to report a vulnerability.
- [`docs/RELEASE.md`](docs/RELEASE.md) — the checklist walked before every tagged release.
- [`docs/FUNCTIONAL_SPEC.md`](docs/FUNCTIONAL_SPEC.md) — what the system does.
- [`docs/DESIGN_SPEC.md`](docs/DESIGN_SPEC.md) — how it is built.
- [`docs/IMPLEMENTATION_PLAN.md`](docs/IMPLEMENTATION_PLAN.md) — milestones and acceptance criteria.
- [`docs/adr/`](docs/adr) — why the decisions were made.

## Quick start

### Docker Compose

The `dev` profile builds the image from this checkout and starts it behind Caddy on `https://localhost`
(and plain `http://localhost:8080`, loopback only), with MinIO and three partitions already created
(`local-a`, `local-b`, `minio`). It has no admin key until you mint one, which the last command does:

```
docker compose -f deploy/docker-compose.yml --profile dev up -d --build --wait
curl -k https://localhost/healthz
docker compose -f deploy/docker-compose.yml --profile dev exec psps-dev \
  dotnet psps.dll auth key create --name dev --scope admin --data-dir /data
```

Take the printed key and talk to the server on its plain-HTTP loopback port (the CLI does not trust the
certificate Caddy's internal CA issues for `https://localhost`):

```
dotnet run --project src/Psps.Cli -- --server http://localhost:8080 --key psps_... status
```

To deploy for real, on a VPS with a real certificate, follow [`deploy/README.md`](deploy/README.md).

### `dotnet run`, no Docker

The server never creates an admin key unless one is asked for on its first start (`PSPS_BOOTSTRAP_ADMIN_KEY`,
FS §18):

```
export PSPS_BOOTSTRAP_ADMIN_KEY="psps_devlocal_$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
dotnet run --project src/Psps.Cli -- serve --data-dir ./.data --listen http://localhost:8080 &
curl http://localhost:8080/healthz
dotnet run --project src/Psps.Cli -- --server http://localhost:8080 --key "$PSPS_BOOTSTRAP_ADMIN_KEY" status
```

From there, add a partition (`docs/providers/README.md`) and start uploading — `psps partition add localfs
--path ./storage --name local-1`, then `psps cp ./some-file.txt ps:/some-file.txt`.

## Installing the CLI

Each tagged release (`.github/workflows/release.yml`, ADR-0029) publishes a self-contained single-file `psps`
binary for Windows, macOS (Apple Silicon) and Linux — no .NET runtime needed. Each archive's name carries the
version, so the commands below first read the latest version off the
[releases page](../../releases/latest)'s redirect:

```
# Linux (x64) and macOS (Apple Silicon): the latest version, e.g. 1.2.3
VERSION=$(curl -sI https://github.com/lockerbill/ps-ps/releases/latest | sed -n 's#^location: .*/tag/v\([^[:space:]]*\).*#\1#Ip')

# Linux (x64)
curl -LO "https://github.com/lockerbill/ps-ps/releases/download/v$VERSION/psps-$VERSION-linux-x64.tar.gz"
tar xzf "psps-$VERSION-linux-x64.tar.gz"
./psps --version

# macOS (Apple Silicon)
curl -LO "https://github.com/lockerbill/ps-ps/releases/download/v$VERSION/psps-$VERSION-osx-arm64.tar.gz"
tar xzf "psps-$VERSION-osx-arm64.tar.gz"
./psps --version
```

```
# Windows (x64), PowerShell 7 (in Windows PowerShell 5.1, leave out -SkipHttpErrorCheck)
$r = Invoke-WebRequest https://github.com/lockerbill/ps-ps/releases/latest -Method Head -MaximumRedirection 0 -SkipHttpErrorCheck -ErrorAction SilentlyContinue
$VERSION = "$($r.Headers.Location)" -replace '^.*/tag/v', ''
Invoke-WebRequest "https://github.com/lockerbill/ps-ps/releases/download/v$VERSION/psps-$VERSION-win-x64.zip" -OutFile psps.zip
Expand-Archive psps.zip
.\psps\psps.exe --version
```

On Linux the binary needs ICU (`libicu`) and does not start without it: ps-ps keeps .NET's invariant
globalization mode off, because NFC path normalisation is a no-op in that mode (ADR-0015). Most desktop
distributions already have it; a minimal or container image may not. On Debian or Ubuntu, `apt install
libicu-dev` pulls in the right version; elsewhere install the distribution's `libicu7x` package (`libicu72`,
`libicu74`, …).

On macOS the binary is unsigned: if the archive came through a browser, run `xattr -d com.apple.quarantine
psps` before the first run, or Gatekeeper refuses to open it.

`SHA256SUMS` on the same release verifies every archive. Point the binary at a running server with
`--server`/`--key` (or `psps profile add`, `docs/providers/README.md`'s per-provider setup docs).

The server itself runs from the image the same workflow pushes to `ghcr.io/<owner>/psps:<version>` (also
`:latest`, `linux/amd64` + `linux/arm64`) — that is what `deploy/docker-compose.yml` pulls; see
[`deploy/README.md`](deploy/README.md).

## Metrics

`GET /metrics` answers the Prometheus text exposition (DS §13) of request counts, transfer bytes,
provider-request outcomes, free bytes per partition, job counts, active upload sessions and part-buffer
bytes. It needs an API key of `ro` scope or above — like any other read — unless `metrics.allowAnonymous` is
set, because partition names and free space are operator data (ADR-0028):

```
curl -H "Authorization: Bearer psps_..." http://localhost:8080/metrics
```

Behind the reference Caddy deployment, `/metrics` is additionally closed at the proxy (`404`) unless
`PSPS_EXPOSE_METRICS` is set — see [`deploy/README.md`](deploy/README.md#metrics) for a full Prometheus
scrape config.

## Building and testing

```
dotnet build -warnaserror
dotnet test
```
