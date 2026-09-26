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
- [`docs/FUNCTIONAL_SPEC.md`](docs/FUNCTIONAL_SPEC.md) — what the system does.
- [`docs/DESIGN_SPEC.md`](docs/DESIGN_SPEC.md) — how it is built.
- [`docs/IMPLEMENTATION_PLAN.md`](docs/IMPLEMENTATION_PLAN.md) — milestones and acceptance criteria.
- [`docs/adr/`](docs/adr) — why the decisions were made.

## Running it

```
dotnet run --project src/Psps.Cli -- serve --data-dir ./.data --listen http://localhost:8080
```

Or with Docker Compose: the dev profile builds the image from this checkout and starts it behind Caddy on
`https://localhost` (and `http://localhost:8080`), with MinIO and three partitions already created
(`local-a`, `local-b`, `minio`):

```
docker compose -f deploy/docker-compose.yml --profile dev up -d --build --wait
```

To deploy on a VPS with a real certificate, follow [`deploy/README.md`](deploy/README.md).

## Installing the CLI

Each tagged release (`.github/workflows/release.yml`, ADR-0029) publishes a self-contained single-file `psps`
binary for Windows, macOS (Apple Silicon) and Linux — no .NET runtime needed. From the
[releases page](../../releases/latest):

```
# Linux (x64)
curl -LO https://github.com/lockerbill/ps-ps/releases/latest/download/psps-<version>-linux-x64.tar.gz
tar xzf psps-<version>-linux-x64.tar.gz
./psps --version

# macOS (Apple Silicon)
curl -LO https://github.com/lockerbill/ps-ps/releases/latest/download/psps-<version>-osx-arm64.tar.gz
tar xzf psps-<version>-osx-arm64.tar.gz
./psps --version

# Windows (x64), PowerShell
Invoke-WebRequest https://github.com/lockerbill/ps-ps/releases/latest/download/psps-<version>-win-x64.zip -OutFile psps.zip
Expand-Archive psps.zip
.\psps\psps.exe --version
```

`SHA256SUMS` on the same release verifies every archive. Point the binary at a running server with
`--server`/`--key` (or `psps profile add`, `docs/providers/README.md`'s per-provider setup docs).

The server itself runs from the image the same workflow pushes to `ghcr.io/<owner>/psps:<version>` (also
`:latest`, `linux/amd64` + `linux/arm64`) — that is what `deploy/docker-compose.yml` pulls; see
[`deploy/README.md`](deploy/README.md).

## Building and testing

```
dotnet build -warnaserror
dotnet test
```
