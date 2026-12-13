# Providers

Every partition is one account on one of these adapters. Files are stored as-is, mirroring the virtual tree
under `<partition.root>/` (default `ps-ps`) — nothing is renamed to an id and nothing is encrypted (ADR-0002,
ADR-0009), so the folder stays readable with the provider's own tools.

- [`localfs.md`](localfs.md) — a local disk or mounted network share.
- [`s3.md`](s3.md) — any S3-compatible bucket: AWS S3, Cloudflare R2, Backblaze B2, MinIO.
- [`gdrive.md`](gdrive.md) — Google Drive.
- [`onedrive.md`](onedrive.md) — OneDrive (personal, business, SharePoint document libraries).
- [`dropbox.md`](dropbox.md) — Dropbox.

## Provider matrix

Every value below is cited from the adapter's own `Capabilities` property and its provider doc — nothing here
is a guess. "—" means the provider declares no flag for that row.

| | LocalFs | S3 | Google Drive | OneDrive | Dropbox |
|---|---|---|---|---|---|
| Adapter | `src/Psps.Adapters.LocalFs` | `src/Psps.Adapters.S3` | `src/Psps.Adapters.GoogleDrive` | `src/Psps.Adapters.OneDrive` | `src/Psps.Adapters.Dropbox` |
| `ServerSideMove` / `ServerSideCopy` | yes / yes | yes / yes | yes / yes | yes / yes | yes / yes |
| `ReportsQuota` | yes (host free space, or `capacityBytes` override) | — | yes | yes | yes |
| `RangeRead` | yes | yes | yes | yes | yes |
| `PreservesMtime` | yes | — | yes | yes | yes |
| `CaseSensitive` | host-probed at build time (Windows: no; most Linux filesystems: yes) | yes | — (Core's sibling guard applies) | — (Core's sibling guard applies) | — (Core's sibling guard applies) |
| `RequiresUploadLength` | — | — | — | **yes** (Graph's fragment `Content-Range` must carry the total; an unknown-size upload is filtered out of placement, ADR-0023) | — |
| Provider hash kind | none recorded | `md5` (single-request), `composite-etag` (multipart/>5 GiB) | `md5` | `quickxor` (business/documentLibrary drives) or `sha256` (personal drives), decided by a one-time drive probe in `CreateAsync`; an unrecognised `driveType` records neither | `dropbox` (SHA-256 of concatenated per-4 MiB-block SHA-256s) |
| Upload cut-off (single-request → resumable) | n/a (one `File.Create`/`File.Move`, any size) | 5 GiB (switched to multipart internally above this) | 5 MiB | 4 MiB | 150 MiB |
| Resumable chunking | n/a | S3 multipart, parts ≥ 5 MiB (S3's own floor); Core sends 32 MiB by default | Google's resumable protocol, chunks aligned to 256 KiB, sent at 8 MiB | Graph's upload-session protocol, fragments aligned to 320 KiB (Graph's ceiling 60 MiB/fragment), sent at 10 MiB | `upload_session` `append_v2`, any size up to 150 MiB, no alignment requirement |
| Quota source | host free space via the OS, or `capacityBytes` config override | `capacityBytes` config (**required** — a bucket reports neither capacity nor used bytes) | `about.get` (`storageQuota`) | the drive document (`GET {DriveRoot}?$select=…,quota`) | `users/get_space_usage` |
| Declared size required for a resumable upload | no | no (S3 multipart never declares a total, FS §5.5) | no | **yes** (`RequiresUploadLength`) | no |
| What a delete does on the provider | `File.Delete` — permanent; ps-ps' own trash is the only recovery | `DeleteObject` — permanent; no bucket versioning is used or relied on | permanent (Drive's own trash is not used, DS §7.3) | goes to OneDrive's own recycle bin — documented, not relied on; ps-ps' own trash is the recovery path | goes to Dropbox's own deleted-files history — documented, not relied on; ps-ps' own trash is the recovery path |
| Live-test env var | n/a (every contract fact runs against a real temp directory in CI) | `PSPS_LIVE_S3_CONFIG` | `PSPS_LIVE_GDRIVE_CONFIG` | `PSPS_LIVE_ONEDRIVE_CONFIG` | `PSPS_LIVE_DROPBOX_CONFIG` |

OneDrive and Dropbox authorise with PKCE for a public client (ADR-0022), so the server holds no client secret
for the ordinary case. Google Drive is a confidential client: it needs both `providers.gdrive.clientId` and
`providers.gdrive.clientSecret` (or the partition's own `clientId`/`clientSecret`), and the Drive flow refuses
to start without a secret. For all three, the server builds the consent URL, exchanges the code and is the
only place a refresh token is ever stored (ADR-0020). `psps partition add gdrive|onedrive|dropbox` and `psps
partition reauth` drive the whole flow from the CLI; see each provider's own doc for the app/registration
steps, which cannot be automated.

## Manual runbook — FS §20 scenarios against real accounts

This is the milestone's live half: bringing up one partition of every kind — Google Drive, Cloudflare R2 (an
S3-compatible bucket), OneDrive, Dropbox, and a local disk — and running FS §20 scenarios 1, 2, 3 and 7
against the mix. **Not run in this environment**: no live account exists for Drive, OneDrive, Dropbox or R2
here (no `PSPS_LIVE_GDRIVE_CONFIG`, `PSPS_LIVE_ONEDRIVE_CONFIG`, `PSPS_LIVE_DROPBOX_CONFIG` or R2 credentials
on this machine), so this section is the exact procedure to run it and an empty table to record the results
in — the same gap M7 left for Drive and closed the same way (`docs/IMPLEMENTATION_PLAN.md`, M7's record).

### 0. Bring up the server and the five partitions

```
dotnet run --project src/Psps.Cli -- serve --data-dir ./.data --listen http://localhost:8080
```

In another shell, against that server (`--server http://localhost:8080 --key psps_...` on every command
below, omitted for brevity):

```
psps partition add localfs --name disk-1 --path /srv/psps-disk-1

psps partition add s3 --name r2-1 \
  --endpoint https://<account-id>.r2.cloudflarestorage.com --region auto \
  --bucket <bucket> --access-key <key> --secret-key <secret> --capacity 50GiB

psps partition add gdrive --name drive-1 --client-id <id> --client-secret <secret>
# opens a browser for consent; --no-browser prints the URL for a headless host

psps partition add onedrive --name onedrive-1 --client-id <id>
# --tenant only if the Entra registration is not "common" (single-tenant / personal-only)

psps partition add dropbox --name dropbox-1 --app-key <key>

psps status
```

`psps status` should show all five `active`.

### 1. Scenario 1 — capacity-aware placement, no rules

> Add three LocalFs partitions of 1 GiB, 2 GiB and 5 GiB. Upload 30 files of 200 MiB with no rules → files
> land such that no partition exceeds capacity − headroom and the fuller partitions are used last; `psps
> status` sums to the expected totals.

Run it across the mixed fleet instead of three same-kind partitions — the CI half
(`tests/Psps.Server.Tests/Acceptance/MixedDeploymentTests.cs`) already proves the placement ordering itself
against fakes, so the live run's job is confirming a REAL 200 MiB file actually lands on each of the five,
round-trips and the provider's own UI shows it:

```
for i in $(seq 1 30); do
  head -c 200MiB /dev/urandom > /tmp/f$i.bin
  psps cp /tmp/f$i.bin ps:/bulk/f$i.bin
done
psps status
```

Check: no partition's `usedBytes` exceeds its `capacityBytes − headroom`; `psps status`'s total equals
30 × 200 MiB; each provider's own web UI (Drive, the R2 dashboard, OneDrive, Dropbox, the local disk) shows
the files that landed on it, at the mirrored path under `ps-ps/bulk/`.

### 2. Scenario 2 — a rule, then its fallback

> Add rule `/photos/** → gdrive-bill`; upload to `/photos/a.jpg` → lands on `gdrive-bill`; `psps rules test
> /photos/a.jpg` shows that rule; fill `gdrive-bill` to headroom → next photo upload falls back to most-free
> and the response header `X-Psps-Partition` shows the fallback.

```
cat > /tmp/rules.yaml <<'EOF'
- name: photos-to-drive
  enabled: true
  match:
    pathGlob: /photos/**
  targets:
    - partition: drive-1
  fallback: most-free
EOF
psps rules import /tmp/rules.yaml

psps cp ./a.jpg ps:/photos/a.jpg
psps stat ps:/photos/a.jpg              # partition: drive-1
psps rules test ps:/photos/a.jpg --size 2MiB
# fill drive-1 to its headroom, then:
psps cp ./b.jpg ps:/photos/b.jpg
psps stat ps:/photos/b.jpg              # partition: whichever of the other four is most free
```

Check: `a.jpg` lands on `drive-1`; `rules test` lists `photos-to-drive` and `drive-1` first; once `drive-1` is
full, `b.jpg` falls back to whichever of the other four is most free, and its response/`stat` names that
partition, not `drive-1`.

### 3. Scenario 3 — rclone

> `rclone sync ./dir ps:photos` then `rclone check` reports 0 differences; `rclone sync` again transfers
> nothing (ETag/mtime stable).

Configure rclone against the S3 surface once (`docs/s3-api.md` §4), then:

```
rclone config create ps s3 provider=Other endpoint=http://localhost:8080 region=us-east-1 \
  access_key_id=<id> secret_access_key=<secret> force_path_style=true

rclone sync ./dir ps:photos
rclone check ./dir ps:photos     # expect: 0 differences
rclone sync ./dir ps:photos      # expect: nothing transferred
```

`rclone sync`'s destination is whatever partition placement chooses for each file — this exercises the S3
surface against the real mixed fleet, not one provider in isolation.

### 4. Scenario 7 — drain

> Set partition `r2-old` to `draining` → all its blobs migrate, shares and paths unchanged, `drained: true`;
> remove it.

```
psps share create ps:/bulk/f1.bin --expires 7d     # note the printed URL; used below
psps partition drain r2-1        # waits for the drain job by default and reports what moved
psps partition show r2-1         # drained: true, usedBytes: 0
psps ls ps:/bulk/                # every path still lists, now on a different partition
curl -I <the share URL from above>   # still 200, same bytes, same token
psps partition remove r2-1
```

Check: `r2-1` reports `drained: true` and `usedBytes: 0`; every path that was on it now resolves to one of
the other four partitions with the same content; the share created before the drain still serves the same
bytes at the same URL afterwards; `r2-1` can then be removed.

### Observed throughput

Fill in from the run above — wall-clock for a single 200 MiB file each way, and the drain's total wall-clock
for however many bytes it moved. Not filled in: no live run has happened in this environment.

| Provider | Upload (200 MiB) | Download (200 MiB) | Notes |
|---|---|---|---|
| LocalFs (`disk-1`) | | | |
| Cloudflare R2 (`r2-1`) | | | |
| Google Drive (`drive-1`) | | | |
| OneDrive (`onedrive-1`) | | | |
| Dropbox (`dropbox-1`) | | | |

| Step | Wall-clock | Bytes moved | Notes |
|---|---|---|---|
| Scenario 7 drain (`r2-1`) | | | |

## Adding OneDrive/Dropbox in the dev Docker Compose profile

`deploy/docker-compose.yml`'s `dev` profile seeds two LocalFs partitions and one MinIO partition
automatically through `PSPS_SEED_PARTITIONS` (FS §18), because neither needs interactive consent. OneDrive
and Dropbox partitions are **not** seeded the same way: `partition add onedrive|dropbox` opens a real browser
for the OAuth consent screen (`--no-browser` prints the URL instead), which a container boot cannot do for
you. Bring the dev profile up first, give it an admin key, then add either provider by hand from the host
against the running server, which the dev profile publishes on `http://localhost:8080`:

```
docker compose -f deploy/docker-compose.yml --profile dev up -d --build --wait
docker compose -f deploy/docker-compose.yml --profile dev exec psps-dev \
  dotnet psps.dll auth key create --name dev --scope admin --data-dir /data
psps --server http://localhost:8080 --key <that key> partition add onedrive --name onedrive-1 --client-id <id>
psps --server http://localhost:8080 --key <that key> partition add dropbox --name dropbox-1 --app-key <key>
```

(Or export `PSPS_BOOTSTRAP_ADMIN_KEY` before the first `up` and use that key.) The OAuth redirect URI is
built from `server.publicUrl`, which the Compose file sets to `https://${PSPS_PUBLIC_HOST}`
(`https://localhost` in dev); register that redirect with the provider app. `deploy/README.md` describes the
rest of the profile.
