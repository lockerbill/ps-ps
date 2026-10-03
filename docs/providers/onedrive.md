# OneDrive provider

Stores files in a OneDrive account (or a SharePoint document library) under a single folder
(`<partition.root>/`, default `ps-ps`), mirroring the virtual tree exactly (ADR-0009): `/photos/2024/cat.jpg`
is the file `cat.jpg` inside `ps-ps/photos/2024`. Nothing is renamed, packed or encrypted, so the folder stays
usable in the OneDrive web UI, the OneDrive desktop client and any other Graph-aware tool.

Graph addresses an item by id (which survives a move) or by path — unlike Drive, both are first-class, so
there is no folder-id cache to maintain.

## Registering the application in Entra ID

ps-ps talks to OneDrive as **your own** Entra ID application registration. There is no ps-ps-hosted client,
and there is no way around this step.

1. Go to [entra.microsoft.com](https://entra.microsoft.com/) (or
   [portal.azure.com](https://portal.azure.com/) → **Microsoft Entra ID**) and **App registrations → New
   registration**.
2. **Supported account types: "Accounts in any organizational directory and personal Microsoft accounts"**
   (the `common` authority). This is what lets one registration work for both a personal `outlook.com`/
   `live.com` account and a work-or-school (Microsoft 365) one — the ordinary case for a single-user proxy.
3. **Redirect URI: "Mobile and desktop applications" platform, `http://127.0.0.1/callback/`.** `psps
   partition add onedrive` completes the flow on a loopback listener at
   `http://127.0.0.1:<ephemeral port>/callback/`, and Entra ID ignores the port on a registered loopback
   redirect for this platform — `http://127.0.0.1/callback/`, with no port, is what to register; it matches
   whatever ephemeral port the listener actually opens. Register `127.0.0.1`, not `localhost`: Entra treats
   them as different hosts, and the loopback listener never binds `localhost`. **This exact combination
   (host, port-ignored, path, platform) has not been run against a real Entra tenant yet — verify it on the
   first live run** and correct this section if Entra's behaviour differs (in particular, whether the
   trailing slash on `/callback/` has to match exactly). Do **not** register a "Web" platform redirect URI
   for this purpose — that platform demands a client secret and a fixed, pre-registered port, neither of
   which a CLI loopback listener can offer.
4. Nothing else to configure under **Authentication** for the ordinary case. Registering the redirect URI
   under the "Mobile and desktop applications" platform is what makes this a **public client** (ADR-0022):
   Entra accepts an authorisation-code-plus-PKCE (RFC 7636) exchange for that platform with no client secret
   at all. (The "Allow public client flows" toggle under **Authentication → Advanced settings** is a
   different thing — it governs the resource-owner-password and device-code grants, neither of which ps-ps
   uses, and leaving it off does not affect the auth-code-plus-PKCE flow this adapter runs.) A client secret
   exists only for a **confidential client**, which a tenant administrator may still insist on for a
   work-or-school registration; ps-ps supports that too (below), but it is the exception, not the rule.
5. **API permissions → Add a permission → Microsoft Graph → Delegated permissions:**
   - **`Files.ReadWrite.All`** — not the narrower `Files.ReadWrite`. `Files.ReadWrite` only ever grants
     access to files the app itself created or the user explicitly picked through a file picker; a rescan
     (FS §4.4) has to see content the user put in the folder by other means (synced from the desktop client,
     shared into it, uploaded from the web UI), and on a business drive the narrower scope simply cannot see
     it. `Files.ReadWrite.All` is what every other adapter's "full" scope (Drive's `drive`, Dropbox's full
     Dropbox access) is doing the same job for.
   - **`offline_access`** — without it Graph hands back an access token and no refresh token, and the
     partition would stop working the moment that access token expires (about an hour later). This is the
     same requirement Drive's `access_type=offline` serves.
   - **`User.Read`** — the one call the OAuth flow makes for itself, to fill the partition's `accountEmail`
     for listings (`GET /me`). Best-effort: a tenant that refuses it still authorises, just without a
     recorded email.
6. Note the **Application (client) ID** from the registration's Overview page. There is nothing else to note
   for a public client — no secret exists to copy.

**A confidential client (optional, untested).** If a tenant administrator requires a client secret, Entra's
own rule is that a secret needs a **"Web" platform redirect URI** — a "Mobile and desktop applications"
redirect (above) is registered as public and Entra refuses a `client_secret` presented against it
(`AADSTS700025`). So a confidential registration needs a **second, Web-platform redirect URI** alongside (or
instead of) the loopback one, and `clientSecret` set on the partition; `OneDriveOAuthFlow` sends the secret
alongside the PKCE verifier whenever one is configured, and Entra is expected to accept it for a Web-platform
redirect — but this path has not been exercised against a real tenant, so treat it as unverified until it
is.

## Where the OAuth client lives

The **server** builds the consent URL and exchanges the authorisation code (ADR-0020, FS §4.2). Unlike
Drive's, that exchange carries **no secret** for the ordinary public-client case — the code is authenticated
with a PKCE verifier the server generated and kept with the pending flow (ADR-0022) — so nothing at all has
to be protected in flight beyond the code itself. The CLI only opens the browser and relays the code back.

The usual setup is one application registration of your own, in the server's settings, and many OneDrive
accounts on it:

```json
{
  "Providers": {
    "Onedrive": {
      "ClientId": "11111111-2222-3333-4444-555555555555"
    }
  }
}
```

That file is `appsettings.json` in the server's **data directory** (FS §18). The same value can come from the
environment instead — `PSPS_Providers__Onedrive__ClientId` — which is what the Docker deployment uses. There
is **no server-wide `clientSecret` setting**: the public-client registration has none, and a confidential
one's secret is configured per partition (below), never server-wide.

A partition may still carry its own `clientId` — a second application registration, or a client whose quota
should not be shared — and what the partition config says wins. On the command line that is `--client-id`,
and `--client-secret` (or `PSPS_ONEDRIVE_CLIENT_SECRET`, so it stays out of shell history) for the rare
confidential-client case. With neither the partition's `clientId` nor the server's `providers.onedrive.clientId`,
`partition add onedrive` fails with a `400` naming `providers.onedrive.clientId`.

## Config

| Field | Type | Required | Default | Secret | Meaning |
|---|---|---|---|---|---|
| `clientId` | string | no | `providers.onedrive.clientId` | no | Application (client) id this partition authorises with. |
| `clientSecret` | string | no | — (no server-wide fallback) | **yes** | Client secret, only for a confidential registration; a public client (the normal case) has none. |
| `refreshToken` | string | yes | — | **yes** | Produced by the OAuth flow; the only credential ps-ps stores. |
| `driveId` | string | no | the signed-in user's own drive | no | Targets a specific drive — a SharePoint document library, or a drive other than the signed-in user's — instead of `/me/drive`. At least six characters of letters, digits, `!`, `.`, `_` or `-`. |
| `driveType` | string | no | probed on first build | no | `personal` \| `business` \| `documentLibrary`. Naming this alongside `driveId` skips the probe (below); naming it alone without `driveId` is not useful, since the probe reads both from the drive document in one call anyway. |
| `accountEmail` | string | no | filled by the flow | no | The account the grant belongs to; shown in partition listings. |
| `tenant` | string | no | `common` | no | The Entra ID authority: `common` (any organisational directory or personal account), `organizations`, `consumers`, a verified domain (`contoso.onmicrosoft.com`) or a tenant GUID. A single-tenant registration refuses `common` outright (`AADSTS50194`) and a personal-account-only one needs `consumers` — either needs this set explicitly. The **same** tenant is used for the OAuth authorisation URL, the code exchange and every later token refresh: `--tenant` on `partition add onedrive` has to reach the consent URL before the partition exists (it travels through `POST /v1/partitions/oauth/start`, same as `--client-id`), and `reauth` reuses the value already stored on the partition. Validated as `^[A-Za-z0-9.-]{1,100}$` — a bad value is refused before it becomes part of a request URL, not echoed back. |

Both secret fields are encrypted at rest with the master key, are never logged, and come back as `"***"` from
`GET /v1/partitions/{id}` and `psps partition show` (FS §4.1).

**The drive probe.** Adding a partition that names neither `driveId` nor `driveType` costs one extra Graph
call (`GET {DriveRoot}?$select=id,driveType,quota,owner`) at build time: the partition's provider-hash
capability follows the DRIVE, not the object (below), and a capability is a promise about every object on
the partition (ADR-0016) — so the drive has to be identified before the adapter is handed to placement. A
config that already names both fields has said everything the probe would have learnt, so it is skipped. A
probe that fails fails the partition add, not the first upload.

## CLI

```
psps partition add onedrive --name <n> [--root <folder>] [--client-id <id>] [--client-secret <secret>]
                            [--drive-id <id>] [--tenant <authority>]
                            [--no-browser] [--priority <n>] [--tag <t>]...
psps partition reauth <name|id> [--no-browser]
```

`add` opens a loopback listener, asks the server for the consent URL, opens a browser at it and waits for
Microsoft to redirect back. `--no-browser` prints the URL instead, for a headless host or an SSH session:
open it on any machine, the redirect goes to `127.0.0.1` on the machine running the CLI.

`reauth` is the same flow against a partition that already exists. It replaces `config.refreshToken`, moves
`updated_at` so the adapter is rebuilt, and runs a health check — which is what clears an
`unreachable (authFailure)` partition (FS §4.3).

**Rotated refresh tokens are persisted.** Entra ID hands back a new refresh token with every refresh, and a
refresh token that goes unused for its inactivity lifetime (90 days) expires. ps-ps writes each rotated token
back into the partition's stored config the moment it arrives — encrypted like every other secret, one field,
without moving `updated_at`, so the adapter that received it keeps running (DS §9.1, ADR-0026) — and a
rotation during `add`'s own pre-flight is what the partition is created with. A restart therefore starts
from the newest token, however long the server has been up; only a grant that is revoked, or left unused for
90 days, needs `psps partition reauth`. A write-back that cannot land (the index busy, the partition removed
at that moment, or edited or re-authorised since the adapter was built, ADR-0030) is logged as a Warning
naming the partition — never the token — and the running adapter carries on with the new token regardless. Dropbox refresh tokens do not rotate, so the write-back never fires
there.

## Health check

One `GET {DriveRoot}?$select=id,driveType,quota,owner`: it proves the refresh token, the application
registration and Graph's availability in a single cheap call, and brings the quota back with it. It runs with
retry off — a health check is a cadence-driven sample, not a request a user is waiting on, and against a dead
account the retry ladder's backoff would dominate the whole check while telling us nothing the next sample
would not. `GetQuotaAsync` reads the same document **with** retry, because that one is on a path — `partition
add`, placement — where a caller is waiting on the answer.

The probe answers two different ways on purpose, the same rule Drive's does (FS §4.3):

- **A refused credential is thrown** (`StorageAuthException`: a `401`, a `403` whose reason is an auth one, or
  a token endpoint answering `invalid_grant`). A thrown auth failure moves the partition to `unreachable` on
  the first failed sweep — no amount of waiting fixes a revoked grant, and the user has to `partition reauth`
  it.
- **Every other failure is a report**, not an exception: an outage, a rate limit, a transport error all come
  back as a health result with `ok: false`, `authFailure: false`, and count towards the breaker's three
  consecutive failures.

## Rate limiting and retries

There is no shared per-client-id token bucket the way Drive needs one: Graph throttles per application **and**
per drive, and says so in the response (`Retry-After`) rather than leaving the client to model a quota it
cannot see. So the pipeline is just `retry( concurrency(4, queue 64)( breaker(5/60 s)( call ) ) )` (DS §5.3),
per partition: at most 6 attempts with jittered exponential backoff from 500 ms to 60 s — unless Graph named a
`Retry-After`, which always wins over the computed backoff — and a circuit that opens after 5 consecutive
failures and stays open for 60 s.

Requests that carry a body — the simple `PUT …:/content` and every resumable fragment — are **never** retried:
the content stream is forward-only and a replay would send a truncated body. A transient failure there
surfaces to the caller, which re-sends the part. When the queue is full the call is answered immediately with
a "OneDrive request queue is full" error, which Core maps to `503 ProviderError retryable=true`.

**The 401 replay.** Graph can refuse a token this process still considers valid (a revoked session, a rotated
key, clock skew). A request without a body gets one automatic replay: the cached access token is invalidated
and the request retried once with a fresh one. A request carrying the caller's stream is never replayed —
it has already been spent.

## Uploads

| Case | How it goes |
|---|---|
| a put of ≤ **4 MiB** | one simple `PUT {ItemByPath}:/content` |
| a bigger put, and every resumable session | Graph's upload-session protocol, fragments aligned to **320 KiB** |

- Every fragment but the last must be a multiple of **320 KiB** — Graph's own requirement, the same shape as
  Drive's 256 KiB rule. ps-ps sends fragments of **10 MiB** (`OneDriveLimits.FragmentSize`), well under
  Graph's own documented ceiling of **60 MiB** per fragment; the remainder under 320 KiB is carried in memory
  and prepended to the next fragment, the same tail-buffer trick Drive's adapter uses.
- **Every fragment's `Content-Range` must carry the object's declared total.** Graph requires the whole size
  up front (`createUploadSession`'s body), so a partition whose driveType is known advertises
  `RequiresUploadLength`, and an upload that cannot declare a length — an S3 multipart upload in particular
  (FS §5.5) — is filtered out of placement before it ever reaches this adapter (ADR-0023), rather than
  failing mid-upload. `BeginUploadAsync` refuses a null total as a backstop, before any request goes out.
- **The adopted-completion path.** When the object's size lands exactly on the 320 KiB grid, the fragment
  carrying the LAST byte finishes the upload: Graph answers `200`/`201` with the driveItem instead of the
  usual `202`. The session adopts that item into its serialised state and `CompleteAsync` reports it without
  another request — the ordinary path for any grid-aligned object, not an edge case.
- **Resuming can skip ahead.** A resumed session probes `GET <uploadUrl>` for `nextExpectedRanges`, Graph's
  own word on where the object actually ends; when Graph holds more bytes than the index recorded (the
  ADR-0017 crash window), the extra bytes are read from the caller and discarded after hashing rather than
  re-sent.
- **A session Graph no longer knows** (`404`/`410` on the upload URL) is unrecoverable — nobody can get those
  bytes back — so it surfaces as `410 UploadExpired` and the client restarts the upload. Graph keeps a session
  for a limited time (about a day, undocumented precisely); do not rely on resuming after a long pause.
- No running hash is kept across a restart: the drive's own hash, taken from `file.hashes` on completion, is
  what a resumed upload is checked against.
- No fragment ever carries an `Authorization` header — the upload URL Graph handed back is itself the
  credential, and Graph refuses a request that brings a second one.

## Provider hashes

**Which hash Graph fills follows the DRIVE, not the object** — this is the one thing that differs from every
other adapter, where the hash kind is a fixed property of the provider:

- **Business and SharePoint document-library drives** report `quickXorHash` — Microsoft's own algorithm,
  published as a spec and implemented in `Psps.Core.Hashing`. Capability `ProviderQuickXor`.
- **Personal Microsoft accounts** report `sha1Hash` and `sha256Hash`. ps-ps uses `sha256Hash`. Capability
  `ProviderSha256`.
- A drive whose `driveType` Graph reports as something else (or that the probe could not read) advertises
  **neither** capability and records no provider hash for its objects — better no promise than a wrong one
  (ADR-0016).

**What this means for scrub.** A metadata or full scrub compares the stored `provider_hash`/`provider_hash_kind`
against what `StatAsync` (or, for a full scrub, a fresh read) reports, but ONLY when the kinds match — two
providers' checksums of the same bytes are different strings, and the kind is what makes them comparable.
Since the kind is fixed per PARTITION (it follows the drive the partition is built on, decided once at
`CreateAsync` and never per object), every object on one OneDrive partition is scrubbed with the same
algorithm; moving a blob from a `personal` OneDrive partition to a `business` one changes its recorded
`provider_hash_kind` the way any cross-provider migration does (DS §9, migration recomputes the hash for the
destination). A single-request put checks Graph's returned hash against the in-flight hash of the *same*
kind and fails the upload on a mismatch; a resumable put does the same at completion.

## What this adapter does and does not store

- **User metadata (`x-amz-meta-*`) is not persisted on OneDrive.** Graph has no general-purpose property bag
  the adapter can round-trip losslessly, so — the same ruling as Drive — the index is the truth for user
  metadata, and an object rebuilt by a rescan comes back without it.
- **Content type and modification time are stored**, because Graph owns those: the adapter advertises
  `PreservesMtime`, and `fileSystemInfo.lastModifiedDateTime` (the time ps-ps set) is what a read prefers over
  `lastModifiedDateTime` (when the service last touched the item). A simple put's `PUT …:/content` carries no
  metadata at all, so the mtime is stamped by a following `PATCH` — and only when the caller named one.
- **A file with no declared content type is stored as `application/octet-stream`.**
- **Case.** OneDrive matches names case-insensitively, so the adapter does not advertise `CaseSensitive` and
  Core applies its own sibling guard (DS §7.5) before an upload — the same one Dropbox needs. Every
  `ObjectInfo` this adapter builds therefore carries the PROVIDER's own spelling in its leaf segment,
  NFC-normalised (ADR-0015): whatever OneDrive actually stored the name as, not necessarily what the caller
  asked for.
- **Move and copy clear the destination name themselves**, the same ADR-0021 rule Drive follows. Both are
  sent with `conflictBehavior:fail`, never `replace`: Graph matches names case-insensitively, so a
  server-side replace of `report.txt` could overwrite a different file called `Report.txt`. On
  `nameAlreadyExists` the adapter stats the destination: a FILE carrying exactly the destination name is
  deleted and the operation retried once; a file whose name differs only by case is refused as a conflict
  and deletes nothing; a FOLDER occupant refuses the move or copy outright and deletes nothing — a folder
  delete would take its whole subtree with it, far beyond what a name collision authorises.
- **A move reports no new hash.** Moving preserves the object's identity, so the caller keeps whatever
  provider hash it already had; only a resumable or simple PUT ever reports a fresh one (ADR-0016).
- **Deletes go to OneDrive's own recycle bin — documented, not relied on.** ps-ps keeps its own trash so that
  restore, retention and purge behave the same on every provider (FS §7); nothing ps-ps deletes depends on
  OneDrive's recycle bin for recovery, and a purge of ps-ps' trash does not touch it.

## Live verification

The OneDrive adapter's unit tests run against a scripted HTTP handler; the contract suite against a real
account. Run it with the partition config as JSON in **`PSPS_LIVE_ONEDRIVE_CONFIG`**:

POSIX:

```bash
PSPS_LIVE_ONEDRIVE_CONFIG='{"clientId":"11111111-2222-3333-4444-555555555555","refreshToken":"M.C1...","accountEmail":"me@outlook.com"}' \
  dotnet test tests/Psps.Adapters.Live
```

PowerShell:

```powershell
$env:PSPS_LIVE_ONEDRIVE_CONFIG = '{"clientId":"11111111-2222-3333-4444-555555555555","refreshToken":"M.C1...","accountEmail":"me@outlook.com"}'
dotnet test tests/Psps.Adapters.Live
```

The refresh token is the one the OAuth flow produced: add a OneDrive partition with `psps partition add
onedrive` and read it out of the server's index, or run the flow once by hand. Without the variable every
fact in that project skips, so it is safe in CI. **Never commit credentials.**

Beyond the shared adapter contract, the live run is what confirms:

- the hash kind really does follow the drive type, and the reported value matches what Graph's own
  `file.hashes` gives for the same object;
- a 25 MiB resumable upload round-trips through fragments that are *not* multiples of 320 KiB (the tail
  carry);
- a **zero-byte** resumable upload completes with a single empty fragment;
- a resumable upload whose declared total is an **exact multiple of 320 KiB** completes through the
  **adopted-completion** path — the driveItem arrives on the last fragment's own response rather than a
  separate completion request;
- `GET /me/drive` reports the account's quota;
- `BeginUploadAsync` with no declared length refuses before any request goes out;
- a move or copy sent with `conflictBehavior:fail` onto an occupied name answers `nameAlreadyExists` (the
  adapter's own clearing depends on seeing it), and whether Graph accepts a case-only rename of an item
  (`Report.txt` → `report.txt`) — if it does not, the adapter refuses the rename as a conflict and nothing is
  deleted, but the rename does not happen.

Every fact writes under a per-test prefix below the partition's `ps-ps/` folder and cleans up what it
creates; the inherited contract facts leave their `t-<guid>/` folders behind, so delete the `ps-ps` folder in
OneDrive afterwards if the account should end up clean.

| Check | Status |
|---|---|
| Scripted-HTTP unit tests (401 replay, `Retry-After`, resumable fragments, adopted completion, session expiry → `UploadExpired`) | **Verified** in CI (`tests/Psps.Adapters.Contract/OneDrive`). |
| Live contract suite against a real account | Not yet run — needs `PSPS_LIVE_ONEDRIVE_CONFIG` (no live OneDrive account available in this environment). |
