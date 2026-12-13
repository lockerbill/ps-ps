# Google Drive provider

Stores files in a Google Drive account under a single folder (`<partition.root>/`, default `ps-ps`), mirroring
the virtual tree exactly (ADR-0009): `/photos/2024/cat.jpg` is the file `cat.jpg` inside `ps-ps/photos/2024`.
Nothing is renamed, packed or encrypted, so the folder stays usable in drive.google.com, the Drive desktop
client and any other Drive tool.

Drive has no paths — only files with ids and parents — so the adapter resolves each level by name and caches
what it finds (DS §7.3).

## Creating the OAuth client

ps-ps talks to Drive as **your own** Google Cloud application. There is no ps-ps-hosted client, and there is
no way around this step.

1. Go to [console.cloud.google.com](https://console.cloud.google.com/) and create a project (or pick one).
2. **APIs & Services → Library → Google Drive API → Enable.**
3. **APIs & Services → OAuth consent screen.** Choose **External** unless you have a Workspace domain, give the
   app a name and your own email as the support and developer contact.
4. **Scopes:** add `https://www.googleapis.com/auth/drive` — the **full** Drive scope.

   `drive.file` is not enough. It only ever shows an app the files that app itself created, so a rescan of a
   folder you filled by other means (FS §4.4) would see nothing, and an index restore could not rebuild the
   namespace. Google treats `drive` as a restricted scope: for a personal project used by you alone that is
   fine, but publishing the app to other users needs their verification process.
5. **Test users:** add the Google account(s) whose Drive you will use, while the app is in *Testing*.
6. **Publish the app.** On the consent screen, press **Publish app** to move it from *Testing* to
   *In production*.

   **This is not optional for a long-lived partition.** A refresh token issued by an app still in *Testing*
   expires after **7 days**, after which every call fails with `invalid_grant` and the partition goes
   `unreachable (authFailure)` until you `psps partition reauth` it. A published app's refresh token lasts
   until it is revoked or unused for six months. Publishing an External app that only you use does not require
   verification as long as you do not distribute it.
7. **Credentials → Create credentials → OAuth client ID → Application type: Desktop app.** Note the client id
   and client secret.

   Desktop app, not Web application: `psps partition add gdrive` completes the flow on a loopback listener at
   `http://127.0.0.1:<ephemeral port>/callback/`, and only a Desktop-app client accepts a loopback redirect on
   an arbitrary port. A Desktop-app client still has a client secret, and in ps-ps that secret never leaves the
   server (below).

## Where the OAuth client lives

The **server** holds the client secret, builds the consent URL and exchanges the authorisation code. The CLI
only opens the browser and relays the code back, so no client secret and no refresh token ever has to be
handled by the client (ADR-0020, FS §4.2).

The usual setup is one OAuth client of your own, in the server's settings, and many Drive accounts on it:

```json
{
  "Providers": {
    "Gdrive": {
      "ClientId": "1234567890-abc.apps.googleusercontent.com",
      "ClientSecret": "GOCSPX-..."
    }
  }
}
```

That file is `appsettings.json` in the server's **data directory** (FS §18). The same values can come from the
environment instead — `PSPS_Providers__Gdrive__ClientId`, `PSPS_Providers__Gdrive__ClientSecret` — which is
what the Docker deployment uses. These two keys are **not** runtime-tunable: they are not in the settings
catalogue, so `PATCH /v1/config` and `psps config set` do not accept them and a change needs a restart.

A partition may still carry its own pair — a second Google Cloud project, or a client whose quota should not be
shared — and what the partition config says wins. On the command line that is `--client-id` / `--client-secret`,
and the secret may arrive in **`PSPS_GDRIVE_CLIENT_SECRET`** instead so it stays out of shell history. With
neither the partition's pair nor the server's, `partition add gdrive` fails with a `400` naming
`providers.gdrive.clientSecret`.

## Config

| Field | Type | Required | Default | Secret | Meaning |
|---|---|---|---|---|---|
| `clientId` | string | no | `providers.gdrive.clientId` | no | OAuth client id this partition authorises with. |
| `clientSecret` | string | no | `providers.gdrive.clientSecret` | **yes** | OAuth client secret. |
| `refreshToken` | string | yes | — | **yes** | Produced by the OAuth flow; the only credential ps-ps stores. |
| `rootFolderId` | string | no | My Drive | no | Drive folder id the partition root is created inside. At least 10 characters of letters, digits, `-` or `_`. |
| `accountEmail` | string | no | filled by the flow | no | The account the grant belongs to; shown in partition listings. |

There is **no `capacityBytes`**: a Drive account reports its own limit and usage through `about.get`, so the
quota comes from the provider (unlike S3, where it has to be declared).

Both secret fields are encrypted at rest with the master key, are never logged, and come back as `"***"` from
`GET /v1/partitions/{id}` and `psps partition show` (FS §4.1).

## CLI

```
psps partition add gdrive --name <n> [--root <folder>] [--client-id <id>] [--client-secret <secret>]
                          [--no-browser] [--priority <n>] [--tag <t>]...
psps partition reauth <name|id> [--no-browser]
```

`add` opens a loopback listener, asks the server for the consent URL, opens a browser at it and waits for
Google to redirect back. `--no-browser` prints the URL instead, for a headless host or an SSH session: open it
on any machine, the redirect goes to `127.0.0.1` on the machine running the CLI.

`reauth` is the same flow against a partition that already exists. It replaces `config.refreshToken`, moves
`updated_at` so the adapter is rebuilt, and runs a health check — which is what clears an
`unreachable (authFailure)` partition (FS §4.3).

## Health check

One `about.get` asking for `storageQuota,user`: it proves the refresh token, the OAuth client and Drive's
availability in a single cheap call, and brings the quota back with it. It runs with retry off — a health check
is a cadence-driven sample, not a request a user is waiting on, and against a dead account the retry ladder's
backoff would dominate the whole check while telling us nothing the next sample would not.

The probe answers two different ways on purpose, because that is how the health service tells the two cases
apart (FS §4.3):

- **A refused credential is thrown** (`StorageAuthException`: a `401`, a `403` whose reason is an auth one, or
  a token endpoint answering `invalid_grant`). A thrown auth failure is recorded with `authFailure: true` and
  moves the partition to `unreachable` **on the first failed sweep** — no amount of waiting fixes a revoked
  grant, and the user has to re-authorise. `invalid_grant` is additionally marked permanent, so it is never
  retried anywhere in the adapter.
- **Every other failure is a report**, not an exception: an outage, a rate limit, a transport error all come
  back as a health result with `ok: false`, `authFailure: false`. Those count towards the breaker's three
  consecutive failures, because the account is fine and the provider may well be back next sample.

The circuit breaker observes the probe either way.

## Rate limiting and retries

Two limits, one inside the other:

- **Per OAuth client id**, shared by every partition using that client: a token bucket of **50 permits per
  second, burst 100, queue 256**. Drive's quota is per user and per project, roughly 12 000 requests a minute;
  50/s ≈ 3 000/min leaves headroom for other clients of the same project. The bucket is a process singleton
  keyed by client id, so two partitions on one client cannot spend the allowance twice.
- **Per partition**: **4 requests in flight**, **64 more may wait**. Four, not S3's sixteen, because the quota
  that matters is the shared per-user one.

The pipeline is `retry( limit( break( call ) ) )` (DS §5.3): at most 6 attempts with jittered exponential
backoff from 500 ms to 60 s, and a circuit that opens after 5 consecutive failures and stays open for 60 s. A
call waiting out its backoff holds no permit.

Requests that carry a body — the multipart POST and every resumable chunk — are **never** retried: the content
stream is forward-only and a replay would send a truncated body. A transient failure there surfaces to the
caller, which re-sends the part. When the queue is full the call is answered immediately with
`Google Drive request queue is full`, which Core maps to `503 ProviderError retryable=true`.

Drive says *why* it refused in `error.errors[].reason`, and the reason decides the mapping, not the status: a
`403` is a rate limit (`userRateLimitExceeded`), a full account (`storageQuotaExceeded`) or a real permission
problem depending only on that field.

## Uploads

| Case | How it goes |
|---|---|
| a single-request put of ≤ 5 MiB | one `uploadType=multipart` POST |
| a bigger put, and every resumable session | Drive's resumable protocol |

The resumable protocol is a session URI plus a sequence of PUTs, each carrying `Content-Range` and each
answered with `308` and the range Drive has committed:

- Every chunk but the last must be a multiple of **256 KiB**. Core's parts are whatever size the client chose,
  so a part is re-cut: the aligned bytes go out and the remainder — always under 256 KiB — is carried in memory
  and prepended to the next part. That tail is the only thing the session buffers.
- Chunks are sent at **8 MiB**, so a 32 MiB part is four PUTs.
- Core's `upload.partSize` default is 32 MiB, which needs no tuning for Drive.
- Because Drive itself reports where the object ends, a resume can **skip ahead**: when Drive holds more bytes
  than the index recorded (ADR-0017's crash window), the re-sent bytes are the ones Drive already has and the
  session discards them after hashing, instead of failing the upload.
- A session Drive no longer knows (404/410 on the session URI) is unrecoverable — nobody can get those bytes
  back — so it surfaces as `410 UploadExpired` and the client restarts the upload. Drive keeps a session for
  about a week.
- No running MD5 is kept across a restart: Drive reports the object's `md5Checksum` at completion.

## Provider hashes

Drive returns `md5Checksum` on the upload's own response, so `provider_hash_kind` is always `md5` and it is the
plain MD5 of the stored bytes — for single-request and resumable uploads alike, with no S3-style composite
ETag to reason about (ADR-0016). A single-request put compares Drive's value against the MD5 ps-ps computed
from the streamed bytes and fails the upload if they differ.

Drive also returns `sha256Checksum` for some files; it is recorded when present but never relied on, and the
adapter does not advertise `ProviderSha256`.

## What this adapter does and does not store

- **User metadata (`x-amz-meta-*`) is not persisted on Drive.** Drive's `appProperties` cap a key and value at
  124 bytes together and the whole map at about 30 entries, so a round trip would silently truncate metadata
  the index already holds losslessly. The index is the truth for user metadata — which also means a Drive
  object rebuilt by a rescan comes back without it (DS §7.3).
- **Content type and modification time are stored**, because Drive owns those; the adapter advertises
  `PreservesMtime`, and a server-side copy carries the source's `modifiedTime` over explicitly.
- **A file with no declared content type is stored as `application/octet-stream`.** Left to sniff the name,
  Drive can decide a `.csv` is a Google Sheet, which is not a file ps-ps could ever read back byte for byte.
- **Duplicate names: the oldest `createdTime` wins.** Drive allows two files with the same name in one folder,
  so "the object at this path" has to be defined. Stat and listings resolve to the oldest, with the file id as
  a tie-break so the choice is stable; the newer one is ignored, never served and **never deleted** (FS §7). A
  rescan reports it as an import conflict (M8).
- **Drive's own trash is not used.** Deletes are permanent at the provider, because ps-ps keeps its own trash
  so that restore, retention and purge behave the same on every provider (FS §7, DS §7.3). Nothing ps-ps
  stores ever ends up in the Drive bin.
- **Move and copy clear the destination name first.** Drive has no atomic rename-over: `files.update` would
  happily leave a second file of the same name in the folder, and "oldest wins" would then keep answering with
  the object that was supposed to be replaced. So any FILE carrying exactly the destination name is deleted and
  the update or copy follows (ADR-0021). A file whose name differs only by case is a different object in
  ps-ps' tree and is never deleted: the move or copy is refused as a conflict instead (the file being moved is
  exempt, so a case-only rename is Drive's plain rename). Core never moves onto a live path without trashing it first, so what is
  deleted here is already a dead name; a crash inside the window leaves the destination missing rather than
  wrong.
- **A folder occupying the destination name is never cleared — the move or copy fails instead.**
  `files.delete` of a Drive folder permanently deletes the folder *and everything under it*, which is not
  what "overwrite this name" asked for, so the adapter refuses and deletes nothing at all (ADR-0021). If you
  see this, something outside ps-ps put a folder where a file belongs; move or rename it in the Drive UI and
  retry.
- **`PutAsync` does not clear a same-named occupant, and does not need to.** Only move and copy clear. An
  upload never lands on its final name: Core writes it to `.psps-upload-<ulid>-<name>` in the destination
  folder (`UploadPreparer`) and `UploadCommitter.CommitNewObjectAsync` then calls `MoveAsync` to put it in
  place — and whatever the path held was trashed one step earlier (FS §7, `CommitNewObjectAsync`: "whatever
  used to be at the path is already in the trash by now"). So the clearing happens exactly once, in the move,
  on a name that is already dead. A `PutAsync` that did its own clearing would be a second provider-delete
  path deleting live content, which FS §7 does not permit.
- **Case.** Drive matches names case-insensitively in its UI and allows duplicates outright, so the adapter
  does not advertise `CaseSensitive` and Core applies its own sibling check.

## FS §20 scenario 11 — revoked grant (manual procedure)

Nothing automated can revoke a real OAuth grant, so this scenario is run by hand. The mechanics are covered in
CI by `tests/Psps.Server.Tests/Acceptance/Scenario11RevokedGrantTests.cs`, which makes a Drive-kinded
partition's health probe throw the same `StorageAuthException` that `invalid_grant` maps to — the same shape
the real probe raises (see "Health check" above), which is what makes the partition flip on the first failed
sweep with `authFailure: true` rather than after three.

With two partitions configured (one Drive partition `drive-1` holding at least one file, and any second
partition) and `health.interval` at its default of 5 minutes:

1. Open [myaccount.google.com/permissions](https://myaccount.google.com/permissions), find your app and press
   **Remove access**.
2. Within one `health.interval`, `psps status` shows `drive-1` as `unreachable` with `authFailure: true`.
   (`psps partition health drive-1` forces the check immediately if you do not want to wait.)
3. `psps cat /path/to/a/file/on/drive-1` — or any read of one of its files — fails fast with
   `503 PartitionUnavailable` naming `drive-1`. It does not hang and it does not reach Google.
4. Reads and writes on the other partition are unaffected; new uploads are placed on it.
5. `psps partition reauth drive-1` opens the consent screen again. After consenting, the command's own health
   check returns the partition to `active`, and the read from step 3 succeeds.

Record the observed timings here when you run it:

| Step | Expected | Observed | Date / account |
|---|---|---|---|
| Revocation → `unreachable (authFailure)` | ≤ one `health.interval` | *not yet run* | |
| Read of a file on the revoked partition | `503 PartitionUnavailable`, immediate | *not yet run* | |
| `reauth` → `active` and the read succeeds | one consent round trip | *not yet run* | |

## Live verification

The Drive adapter's unit tests run against a scripted HTTP handler; the contract suite against a real account.
Run it with the partition config as JSON in **`PSPS_LIVE_GDRIVE_CONFIG`**:

```
PSPS_LIVE_GDRIVE_CONFIG='{"clientId":"1234567890-abc.apps.googleusercontent.com","clientSecret":"GOCSPX-...","refreshToken":"1//0a...","accountEmail":"me@gmail.com"}' \
  dotnet test tests/Psps.Adapters.Live
```

The refresh token is the one the OAuth flow produced: add a Drive partition with `psps partition add gdrive`
and read it out of the server's index, or run the flow once by hand. Without the variable every fact in that
project skips, so it is safe in CI. **Never commit credentials.**

Beyond the shared adapter contract, the first live run is what confirms:

- the provider hash is Drive's own `md5Checksum`, reported as kind `md5`;
- duplicate names really do resolve to the oldest `createdTime`, and the newer file is left alone;
- the folder-id cache is invalidated by a move, so the destination path resolves to the folder that moved;
- a 20 MiB resumable upload round-trips through parts that are *not* multiples of 256 KiB (the tail carry);
- a **zero-byte** resumable upload completes — Drive's `Content-Range: bytes */0` completion, which the
  scripted tests could only assert against a script of their own making;
- a resumable upload whose declared total is an **exact multiple of 256 KiB** (8 MiB) completes and round-trips,
  the case where the aligner carries no tail and the last chunk ends exactly on the total;
- `about.get` reports the account's quota.

The 2 GiB restart-resume acceptance is a separate, env-gated fact in the server suite:

```
PSPS_LIVE_GDRIVE_CONFIG='{"clientId":"...","clientSecret":"...","refreshToken":"1//0a..."}' \
  dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Live
```

It boots a real Kestrel server, adds a Drive partition, uploads 2 GiB in 32 MiB parts, restarts the server
after 20 of the 64 parts (> 30 %), resumes from the `nextPart` the server reports and checks the stored
SHA-256. It deletes the object afterwards. Expect it to take as long as your upstream link needs.

Both runs write under the partition's `ps-ps/` folder. The provider-specific facts clean up after themselves;
the inherited contract facts leave `ps-ps/t-<guid>/` folders behind, so delete that folder in Drive afterwards
if the account should end up clean.

| Check | Status |
|---|---|
| Scripted-HTTP unit tests (308 + `Range`, 5xx mid-upload, 404 session expiry → `UploadExpired`) | **Verified** in CI (`tests/Psps.Adapters.Contract/GoogleDrive`). |
| Scenario 11 mechanics (health flip, 503, isolation, reauth) | **Verified** in CI (`Scenario11RevokedGrantTests`). |
| Live contract suite against a real account | Not yet run — needs `PSPS_LIVE_GDRIVE_CONFIG`. |
| 2 GiB restart-resume | Not yet run — needs `PSPS_LIVE_GDRIVE_CONFIG`. |
| Scenario 11 end to end against a real revoked grant | Not yet run — manual procedure above. |
