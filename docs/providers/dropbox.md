# Dropbox provider

Stores files in a Dropbox account under a single folder (`<partition.root>/`, default `ps-ps`), mirroring the
virtual tree exactly (ADR-0009): `/photos/2024/cat.jpg` is the file `cat.jpg` inside `ps-ps/photos/2024`.
Nothing is renamed, packed or encrypted, so the folder stays usable in the Dropbox web UI, the Dropbox desktop
client and any other Dropbox API-aware tool.

Dropbox addresses an object by path or by a stable `id:` string (which survives a move) — the adapter records
the id and uses it for every move, copy and delete, so a rename elsewhere in the account never breaks a
reference ps-ps holds.

## Creating the app

ps-ps talks to Dropbox as **your own** Dropbox API app. There is no ps-ps-hosted client, and there is no way
around this step.

1. Go to the [App Console](https://www.dropbox.com/developers/apps) and **Create app**.
2. **Choose an API: "Scoped access."** This is the only kind Dropbox issues new apps.
3. **Choose the type of access you need: "Full Dropbox," not "App folder."** An app-folder app is sandboxed to
   one folder it creates itself and can never see anything else in the account — a rescan (FS §4.4) has to see
   content the user put in `ps-ps/` by other means (synced from the desktop client, shared into it, uploaded
   from the web UI), and an app-folder app simply cannot see it. This is the same reason OneDrive's adapter
   needs `Files.ReadWrite.All` and not the narrower `Files.ReadWrite`, and Drive's needs the full `drive`
   scope and not `drive.file`.
4. Name the app anything; note the **App key** once the app exists — there is nothing else to note for a
   public client, since no secret is normally issued to a desktop application (below).
5. **Permissions tab → check these scopes, then Submit:**
   - **`files.content.write`** and **`files.content.read`** — upload, download, move, copy, delete.
   - **`files.metadata.write`** and **`files.metadata.read`** — stat, list, create folders.
   - **`account_info.read`** — the one call the OAuth flow makes for itself, to fill the partition's
     `accountEmail` for listings (`users/get_current_account`). Best-effort: an app without it still
     authorises, just without a recorded email.
6. **Settings tab → OAuth 2 → Redirect URIs: add `http://127.0.0.1/callback/`.** `psps partition add dropbox`
   completes the flow on a loopback listener at `http://127.0.0.1:<ephemeral port>/callback/`; register the
   bare host with no port — Dropbox, like Entra ID, ignores the port on a registered loopback redirect and
   matches whatever ephemeral port the listener actually opens. **This exact combination has not been run
   against a real Dropbox app yet — verify it on the first live run** and correct this section if Dropbox's
   behaviour differs (in particular, whether the trailing slash on `/callback/` has to match exactly).

That is the whole registration. Nothing under **Permissions** or **Settings** needs a secret: ps-ps
authorises with PKCE (RFC 7636) instead, exactly like OneDrive (ADR-0022), so a desktop install never has to
hold the app's secret at all. **A confidential app (optional, untested)** may still generate one under
**Settings → OAuth 2 → Generate** and configure it on the partition (below); `DropboxOAuthFlow` sends it
alongside the PKCE verifier whenever one is configured, but this path has not been exercised against a real
app, so treat it as unverified until it is.

## Where the OAuth client lives

The **server** builds the consent URL and exchanges the authorisation code (ADR-0020, FS §4.2). Like
OneDrive's, that exchange carries **no secret** for the ordinary public-client case — the code is
authenticated with a PKCE verifier the server generated and kept with the pending flow (ADR-0022) — so nothing
at all has to be protected in flight beyond the code itself. The CLI only opens the browser and relays the
code back.

The usual setup is one app of your own, in the server's settings, and many Dropbox accounts on it:

```json
{
  "Providers": {
    "Dropbox": {
      "AppKey": "abcdefghijklmno"
    }
  }
}
```

That file is `appsettings.json` in the server's **data directory** (FS §18). The same value can come from the
environment instead — `PSPS_Providers__Dropbox__AppKey` — which is what the Docker deployment uses. There is
**no server-wide `appSecret` setting**: the public-client app has none, and a confidential one's secret is
configured per partition (below), never server-wide.

A partition may still carry its own `appKey` — a second app, or an app whose quota should not be shared — and
what the partition config says wins. On the command line that is `--app-key`, and `--app-secret` (or
`PSPS_DROPBOX_APP_SECRET`, so it stays out of shell history) for the rare confidential-app case. With neither
the partition's `appKey` nor the server's `providers.dropbox.appKey`, `partition add dropbox` fails with a
`400` naming the missing setting.

## `token_access_type=offline` and access-token lifetime

The consent URL always carries `token_access_type=offline`: without it Dropbox hands back only a short-lived
access token — **four hours** — and no refresh token, and the partition would stop working the moment that
access token expired. `offline` is what asks for a refresh token at all, the same job Drive's
`access_type=offline` and OneDrive's `offline_access` scope do.

## Config

| Field | Type | Required | Default | Secret | Meaning |
|---|---|---|---|---|---|
| `appKey` | string | no | `providers.dropbox.appKey` | no | App key this partition authorises with. |
| `appSecret` | string | no | — (no server-wide fallback) | **yes** | App secret, only for a confidential app; a public client (the normal case) has none. |
| `refreshToken` | string | yes | — | **yes** | Produced by the OAuth flow; the only credential ps-ps stores. |
| `accountEmail` | string | no | filled by the flow | no | The account the grant belongs to; shown in partition listings. |

Both secret fields are encrypted at rest with the master key, are never logged, and come back as `"***"` from
`GET /v1/partitions/{id}` and `psps partition show` (FS §4.1).

## CLI

```
psps partition add dropbox --name <n> [--root <folder>] [--app-key <key>] [--app-secret <secret>]
                            [--no-browser] [--priority <n>] [--tag <t>]...
psps partition reauth <name|id> [--no-browser]
```

`add` opens a loopback listener, asks the server for the consent URL, opens a browser at it and waits for
Dropbox to redirect back. `--no-browser` prints the URL instead, for a headless host or an SSH session: open
it on any machine, the redirect goes to `127.0.0.1` on the machine running the CLI.

`reauth` is the same flow against a partition that already exists. It replaces `config.refreshToken`, moves
`updated_at` so the adapter is rebuilt, and runs a health check — which is what clears an
`unreachable (authFailure)` partition (FS §4.3).

## Health check

One `users/get_space_usage`: it proves the refresh token, the app and Dropbox's availability in a single cheap
call, and brings the quota back with it. It runs with retry off — a health check is a cadence-driven sample,
not a request a user is waiting on, and against a dead account the retry ladder's backoff would dominate the
whole check while telling us nothing the next sample would not. `GetQuotaAsync` reads the same call **with**
retry, because that one is on a path — `partition add`, placement — where a caller is waiting on the answer.

The probe answers two different ways on purpose, the same rule every OAuth provider's does (FS §4.3):

- **A refused credential is thrown** (`StorageAuthException`: a `401`, or a token endpoint answering
  `invalid_grant`). A thrown auth failure moves the partition to `unreachable` on the first failed sweep — no
  amount of waiting fixes a revoked grant, and the user has to `partition reauth` it.
- **Every other failure is a report**, not an exception: an outage, a rate limit, a transport error all come
  back as a health result with `ok: false`, `authFailure: false`, and count towards the breaker's three
  consecutive failures.

## Rate limiting and retries

The pipeline is `retry( concurrency(4, queue 64)( breaker(5/60 s)( call ) ) )` (DS §5.3), per partition: at
most 6 attempts with jittered exponential backoff from 500 ms to 60 s — unless Dropbox named a `Retry-After`
(either the header or `error.retry_after` in the body; the header wins), which always wins over the computed
backoff — and a circuit that opens after 5 consecutive failures and stays open for 60 s.

Requests that carry a body — `files/upload` and every `upload_session/append_v2` — are **never** retried: the
content stream is forward-only and a replay would send a truncated body. A transient failure there surfaces
to the caller, which re-sends the part. When the queue is full the call is answered immediately with a
"Dropbox request queue is full" error, which Core maps to `503 ProviderError retryable=true`.

**`too_many_write_operations`.** Dropbox's own namespace lock — another write to the same folder tree was in
flight — comes back as either a `409` (inside a write error) or a `429`, and in both cases a later attempt
succeeds, so it is treated as rate-limiting rather than a refusal.

**The 401 replay.** Dropbox can refuse a token this process still considers valid (a revoked session, a
rotated key). A request without a body gets one automatic replay: the cached access token is invalidated and
the request retried once with a fresh one. A request carrying the caller's stream is never replayed — it has
already been spent.

## Uploads

| Case | How it goes |
|---|---|
| a put of ≤ **150 MiB** | one simple `files/upload` |
| a bigger put, and every resumable session | `upload_session/start` → `append_v2` → `finish` |

- **150 MiB is Dropbox's own ceiling** for both a single `files/upload` call and one `append_v2`
  (`DropboxLimits.Default`) — there is no smaller chunk size ps-ps imposes on top of it, unlike OneDrive's
  320 KiB-aligned 10 MiB fragments.
- **No alignment requirement.** Every append may be any size up to 150 MiB; nothing is carried between parts
  the way OneDrive's tail-buffer trick has to.
- **No declared total is required**, so `BeginUploadAsync` sets no `RequiresUploadLength`: an S3 multipart
  upload of unknown size can be placed on a Dropbox partition (unlike OneDrive, whose fragment protocol
  requires the whole size up front).
- **Resuming reconciles by offset.** Dropbox is the authority on how many bytes a session holds: an append at
  the wrong offset is refused with `incorrect_offset` and the `correct_offset` it actually holds, and a
  resumed session rewinds to that — re-sending only the bytes the index remembers past it and dropping bytes
  Dropbox already has that the index never recorded (ADR-0017's crash window).
- **A session Dropbox no longer knows** (`not_found`, or `closed` after a finish) is unrecoverable — nobody can
  get those bytes back — so it surfaces as `410 UploadExpired` and the client restarts the upload. Dropbox
  keeps a session for about 48 hours; do not rely on resuming after a longer pause.
- No fragment ever needs a second credential — the same bearer token authorises every call in a session, unlike
  OneDrive's upload URL which is itself the credential.

## `content_hash`

Dropbox's own hash (DS §7.6, implemented in `Psps.Core.Hashing.DropboxContentHash`): split the content into
4 MiB blocks, SHA-256 each block, concatenate the digests, SHA-256 the concatenation. An empty file still gets
a hash — SHA-256 of nothing, since it has zero blocks. A single-request put checks Dropbox's returned hash
against the in-flight hash of the same kind and fails the upload on a mismatch; a resumable put does the same
at completion, since no running hash survives a restart.

**What this means for scrub.** A metadata or full scrub compares the stored `provider_hash` against what a
fresh `get_metadata`/download reports, using the same `content_hash` algorithm every Dropbox object on every
Dropbox partition speaks — unlike OneDrive, where the hash kind varies by drive type, Dropbox's is fixed.

## What this adapter does and does not store

- **User metadata (`x-amz-meta-*`) is not persisted on Dropbox.** Dropbox has no general-purpose property bag
  the adapter can round-trip losslessly, so — the same ruling as Drive and OneDrive — the index is the truth
  for user metadata, and an object rebuilt by a rescan comes back without it.
- **`client_modified` is stored**, because Dropbox owns it: the adapter advertises `PreservesMtime`, and the
  time ps-ps set on upload is what a read reports back, distinct from `server_modified` (when Dropbox itself
  last touched the file).
- **Content type is not stored**: Dropbox derives one from the file's name on download rather than keeping a
  separate stored value, so nothing is sent on upload and nothing is read back.
- **Case.** Dropbox matches names case-insensitively, so the adapter does not advertise `CaseSensitive` and
  Core applies its own sibling guard (DS §7.5) before an upload — the same one OneDrive needs — and writing
  `Report.txt` and then `report.txt` on the same partition answers `409`, not a silent second write. Every
  `ObjectInfo` this adapter builds therefore carries the PROVIDER's own spelling in its leaf segment,
  NFC-normalised (ADR-0015): whatever Dropbox actually stored the name as, not necessarily what the caller
  asked for.
- **Move and copy clear the destination name first**, the same ADR-0021 rule Drive and OneDrive follow:
  Dropbox never overwrites on `move_v2`/`copy_v2` and answers `to/conflict/file` for an occupied destination,
  so a FILE carrying exactly the destination name is deleted by id and the operation retried once, while a
  file whose name differs only by case (`Report.txt` found for `report.txt`) is refused as a conflict and a
  FOLDER occupant refuses the move or copy outright — neither deletes anything; a folder delete would take its
  whole subtree with it, far beyond what a name collision authorises.
- **A move reports no new hash.** Moving preserves the object's identity, so the caller keeps whatever
  provider hash it already had; only a resumable or simple upload ever reports a fresh one (ADR-0016). A copy
  DOES report a fresh hash — it falls out of `copy_v2`'s own response, costs no extra request, and is the same
  value the source already held.
- **Deletes go to Dropbox's own deleted-files history — documented, not relied on.** ps-ps keeps its own trash
  so that restore, retention and purge behave the same on every provider (FS §7); nothing ps-ps deletes
  depends on Dropbox's history for recovery, and a purge of ps-ps' trash does not touch it.

## Live verification

The Dropbox adapter's unit tests run against a scripted HTTP handler; the contract suite against a real
account. Run it with the partition config as JSON in **`PSPS_LIVE_DROPBOX_CONFIG`**:

POSIX:

```bash
PSPS_LIVE_DROPBOX_CONFIG='{"appKey":"abcdefghijklmno","refreshToken":"...","accountEmail":"me@example.com"}' \
  dotnet test tests/Psps.Adapters.Live
```

PowerShell:

```powershell
$env:PSPS_LIVE_DROPBOX_CONFIG = '{"appKey":"abcdefghijklmno","refreshToken":"...","accountEmail":"me@example.com"}'
dotnet test tests/Psps.Adapters.Live
```

The refresh token is the one the OAuth flow produced: add a Dropbox partition with `psps partition add
dropbox` and read it out of the server's index, or run the flow once by hand. Without the variable every fact
in that project skips, so it is safe in CI. **Never commit credentials.**

Beyond the shared adapter contract, the live run is what confirms:

- the `content_hash` a put reports matches both a local computation over the same bytes and what a raw
  `files/get_metadata` independently reports;
- a **320 MiB** resumable upload round-trips through several real `append_v2` calls (drop to a smaller total
  and note it if the live account cannot hold that much);
- a **zero-byte** resumable upload completes with no append at all;
- `users/get_space_usage` reports the account's quota;
- whether `move_v2` accepts a case-only rename of a file (`Report.txt` → `report.txt`) — if it answers
  `to/conflict/file` instead, the adapter refuses the rename as a conflict and nothing is deleted, but the
  rename does not happen.

The case-insensitivity fact — writing `Report.txt` then `report.txt` answers `409` — runs separately, through
the **Server harness** (`Psps.Server.Tests.Api.DropboxCaseGuardTests`): against a real Dropbox partition when
`PSPS_LIVE_DROPBOX_CONFIG` is set, otherwise against a scripted stand-in, so it always runs in the normal
suite even with no live account.

Every fact writes under a per-test prefix below the partition's `ps-ps/` folder and cleans up what it creates;
the inherited contract facts leave their `t-<guid>/` folders behind, so delete the `ps-ps` folder in Dropbox
afterwards if the account should end up clean.

| Check | Status |
|---|---|
| Scripted-HTTP unit tests (401 replay, `Retry-After`, resumable sessions, `incorrect_offset` rewind, session expiry → `UploadExpired`) | **Verified** in CI (`tests/Psps.Adapters.Contract/Dropbox`). |
| Live contract suite against a real account | Not yet run — needs `PSPS_LIVE_DROPBOX_CONFIG` (no live Dropbox account available in this environment). |
