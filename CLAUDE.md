# ps-ps — agent instructions

ps-ps ("Personal Storage Proxy Server", binary `psps`) presents many cloud storage accounts as one storage. Each account is a **partition**; the proxy decides where files live. Single user, .NET 10, one container, REST + S3-compatible API.

## Read these first, in this order

1. `docs/FUNCTIONAL_SPEC.md` — what the system does. Authoritative on behaviour.
2. `docs/DESIGN_SPEC.md` — how it is built: projects, data model, adapter contract, pipelines, security, tests.
3. `docs/IMPLEMENTATION_PLAN.md` — the milestone you are working on and its acceptance criteria.
4. `docs/adr/` — why decisions were made. Do not re-litigate them; add a new ADR if a change is truly needed.

## Hard constraints

- **.NET 10 / C# 14**, ASP.NET Core minimal APIs, EF Core + SQLite. No other web framework, no other database.
- `Psps.Core` must not reference ASP.NET, EF Core or any provider SDK. Interfaces only.
- Never buffer a whole file in memory or on disk. The only disk buffer is the bounded multipart part buffer (`DESIGN_SPEC §6.3`).
- Files are stored **as-is** on providers, mirroring the virtual tree under `ps-ps/`. No encryption, no renaming to ids (ADR-0002, ADR-0009).
- Top-level folders are S3 buckets and must satisfy bucket-name rules (ADR-0010).
- Deletes and overwrites go to trash. The complete list of code paths allowed to delete a provider object is in `FUNCTIONAL_SPEC.md §7`; rescan and scrub never delete anything.
- Multipart parts are forwarded and hashed strictly in order (DS §6.2); never compute a blob's SHA-256 any other way.
- Secrets are encrypted at rest with the master key and never logged or returned by the API.
- Warnings are errors. Nullable enabled. No `TODO` without an issue reference.

## Workflow

- Work milestone by milestone (`IMPLEMENTATION_PLAN.md`). Do not pull later-milestone features forward.
- Tests are part of the milestone: unit tests in `Psps.Core.Tests`, adapter behaviour in the contract suite (`Psps.Adapters.Contract`), HTTP behaviour in `Psps.Server.Tests` via `WebApplicationFactory` with LocalFs partitions.
- Commit messages: `M<n>.<step>: <what>`. Keep commits per plan step.
- If the implementation must deviate from a spec, update the spec **and** add `docs/adr/00NN-<slug>.md` in the same commit.
- Run before every commit: `dotnet build -warnaserror && dotnet test`. Conformance tests (`Psps.S3Conformance`) need Docker; run them for M5+ changes touching the S3 surface.
- Live provider tests (`Psps.Adapters.Live`) require env vars `PSPS_LIVE_<PROVIDER>_CONFIG`; never run them in CI by default and never commit credentials.

## Commands

```
dotnet build
dotnet test                                   # unit + index + contract(LocalFs; MinIO via Testcontainers when Docker is available, otherwise skipped) + integration
dotnet test tests/Psps.S3Conformance -- --filter-trait Category=Conformance   # rclone/aws-cli/TransferUtility; needs Docker, or rclone+aws on PATH
dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf --filter-not-trait Category=Release   # what CI's main test step runs
dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Release       # the release version fact (VersionTests.cs); a real `dotnet publish` subprocess, slow — release.yml and Task 11 run it
# A trait filter must name one project: an assembly the filter matches nothing in reports "zero tests ran", which fails the run.
PSPS_LIVE_S3_CONFIG='{...}' dotnet test tests/Psps.Adapters.Live                          # live adapter contract; PSPS_LIVE_GDRIVE_CONFIG for Drive (docs/providers/gdrive.md), PSPS_LIVE_ONEDRIVE_CONFIG for OneDrive (docs/providers/onedrive.md), PSPS_LIVE_DROPBOX_CONFIG for Dropbox (docs/providers/dropbox.md)
PSPS_LIVE_GDRIVE_CONFIG='{...}' dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Live   # the 2 GiB Drive restart-resume acceptance
# Both skip cleanly when the variable is unset, which is why Live needs no CI exclusion. Never commit credentials.
dotnet run --project src/Psps.Cli -- serve --data-dir ./.data --listen http://localhost:8080
dotnet run --project src/Psps.Cli -- --server http://localhost:8080 --key psps_... status [--integrity] [--jobs]
# M8 operator commands (all through the REST client; --no-wait prints the job id for `psps jobs watch`):
#   psps migrate ps:/path --to <partition>                     # one blob to another partition
#   psps rebalance plan [--mode rules|even] [--dry-run] · psps rebalance apply <planId> [--no-wait]
#   psps scrub [--level metadata|full] [--partition] [--sample 5] [--no-wait] · psps integrity list [--partition]
#   psps partition drain <name|id> [--no-wait] · psps partition rescan <name> [--adopt-missing-as-deleted]
#   psps index snapshot [--no-wait] · psps index list · psps index rescan · psps index rebuild
#   psps jobs requeue <id>                                     # a failed|cancelled job, from its checkpoint
#   psps share create ps:/path [--expires 7d] [--expires-at <RFC3339>] [--max-downloads n] [--password pw]  # prints the one-time URL
dotnet run --project src/Psps.Cli -- index restore --from localfs --path /srv/backup --data-dir ./.data   # no server needed; --list first to see what is there
PSPS_RESTORE_FROM=/tmp/psps-index-20260916T030000Z.db.gz dotnet run --project src/Psps.Cli -- serve --data-dir ./.data   # same thing, server-side; refuses if ./.data already holds an index
docker compose -f deploy/docker-compose.yml --profile dev up      # server + caddy + minio + seeded localfs partitions
```

## Layout

`src/Psps.Core` (domain, services, abstractions) · `src/Psps.Index` (EF Core) · `src/Psps.Adapters.{LocalFs,S3,GoogleDrive,OneDrive,Dropbox}` · `src/Psps.Server` (REST, S3, share endpoints, hosting) · `src/Psps.Client` (typed REST client) · `src/Psps.Cli` (System.CommandLine; hosts `serve`) · `tests/*` · `deploy/` · `docs/`.

## Conventions

- File-scoped namespaces; records for DTOs and value objects; `sealed` by default.
- All I/O async with `CancellationToken` last. No sync-over-async.
- IDs are a type prefix plus a ULID (`n_01J…`, see DS §3.2); timestamps UTC unix-ms in SQLite, `DateTimeOffset` in code.
- Errors: throw the `StorageException` subtypes from adapters and the Core exception types from services; the HTTP layer maps them (FS §15). Never return error codes as strings from services.
- Log with Serilog structured properties; never interpolate user paths or secrets into message templates.
