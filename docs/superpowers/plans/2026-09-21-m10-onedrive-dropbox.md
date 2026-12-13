# M10 — OneDrive and Dropbox adapters

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf` before every commit. Steps use checkbox syntax. Live tests (`PSPS_LIVE_ONEDRIVE_CONFIG`, `PSPS_LIVE_DROPBOX_CONFIG`) are run by hand, never in CI, and their results go in the report and the Acceptance table.

**Goal:** Two production adapters — `Psps.Adapters.OneDrive` (Microsoft Graph) and `Psps.Adapters.Dropbox` — that pass the adapter contract suite against real accounts (live, env-gated), stream without buffering, resume uploads across restarts, map every provider failure to the `StorageException` taxonomy, honour `Retry-After`, and are reachable from the CLI through the existing browser OAuth flow (`psps partition add onedrive|dropbox`, `psps partition reauth`) extended to **public OAuth clients with PKCE** — neither provider issues a client secret to a desktop app. With them, a mixed deployment (Drive + R2 + OneDrive + Dropbox + LocalFs) runs FS §20 scenarios 1–3 and 7.

**Architecture:** DS §7.4 (OneDrive: `/ps-ps` under the drive root, ≤ 4 MiB simple `PUT /content`, else `createUploadSession` with 320 KiB-aligned fragments and the same tail buffer Drive uses, `GET /me/drive` quota, `PATCH` move, asynchronous `copy` with monitor polling, QuickXorHash, `fileSystemInfo.lastModifiedDateTime`), DS §7.5 (Dropbox: `/ps-ps`, ≤ 150 MiB `files/upload`, else `upload_session/start|append_v2|finish` with sequential offsets, `users/get_space_usage`, `files/move_v2`/`copy_v2`, Dropbox content hash, `client_modified`, case-insensitive), DS §7.6 (`QuickXorHash` and `DropboxContentHash` already exist in `Psps.Core.Hashing`), DS §5 (adapter contract), DS §5.3 (resilience: concurrency 4, queue 64, retry max 6 / cap 60 s, breaker 5/60 s, `retry( limit( break( call ) ) )`; both providers additionally honour `Retry-After`), DS §5.4 (error taxonomy), DS §6.2 + ADR-0017 (rewind), DS §9.1 (refresh tokens encrypted), FS §4.2/§4.3 (add verifies access, creates the root, reads quota; `authFailure` → `unreachable`; `reauth`), FS §5.4–5.5 (placement; **new**: a partition that cannot take an upload of unknown length is filtered out rather than failing it), FS §13, §17, §18, §20 scenarios 1–3 and 7.

Both adapters are **hand-written over `HttpClient`** — no `Microsoft.Graph`, no `Dropbox.Api`. DS §7.4 names this as the agent's choice and it is the same reasoning DS §7.2 gives for `AmazonS3Client` over `TransferUtility`: each adapter speaks about a dozen endpoints, needs forward-only streaming bodies it controls, and must keep its own retry off the body-carrying calls. It also keeps the dependency set unchanged — no new packages in `Directory.Packages.props`.

**Tech Stack:** BCL `HttpClient` + `System.Text.Json`; `Microsoft.Extensions.Http.Resilience 10.9.0` (Polly v8) for the pipelines; `Psps.Core.Hashing` for QuickXor/Dropbox/MD5/SHA-256. Tests: the existing scripted `HttpMessageHandler` (moved to a provider-neutral home in Task 2), xunit.v3, FluentAssertions 7.

**Spec:** FS §4.1–4.3, §5.4–5.5, §6.2, §8.2, §13, §15, §17, §18, §20.1–3, §20.7; DS §5.1–5.4, §6.2, §7.4, §7.5, §7.6, §9.1, §14; ADR-0002, ADR-0009, ADR-0016, ADR-0017, ADR-0020, ADR-0021; `docs/IMPLEMENTATION_PLAN.md` M10.

## Global Constraints

- Same as M1–M9: `Psps.Core` references no ASP.NET, no EF Core and no provider SDK (the two new adapters live in their own projects; the only Core additions here are provider-neutral); never buffer a whole file (the only in-memory buffers these adapters add are the sub-320 KiB OneDrive tail and Dropbox's zero-byte probe); files stored as-is under `<root>/` mirroring the virtual tree (ADR-0002, ADR-0009); only FS §7 paths delete a provider object (each adapter's destination-clearing is the ADR-0021 clause already in FS §7 — the executor must confirm the clause covers the two new providers and widen its wording if it names Drive only); secrets (refresh token, client secret where one exists, PKCE verifier, access tokens) are encrypted at rest or memory-only, never logged, never returned by the API, never echoed in a `StorageException` message; warnings as errors; nullable; all I/O async with `CancellationToken` last; no `TODO` without an issue reference.
- Adapters throw only `StorageException` subtypes. OneDrive: `itemNotFound`/404 → `StorageNotFoundException`; `nameAlreadyExists`/409 → `StorageConflictException`; `quotaLimitReached`/`insufficientQuota`/507 → `StorageQuotaExceededException`; `unauthenticated`/401, `accessDenied`/403 and any token-endpoint refusal → `StorageAuthException` (`invalid_grant` marked permanent in `Exception.Data`); `activityLimitReached`/429 → `StorageRateLimitedException`; `serviceNotAvailable`/5xx, transport → `StorageUnavailableException`; 404/410 **on an upload-session URL** → `StorageSessionLostException`. Dropbox: HTTP 409 is an endpoint error whose `error_summary` tag decides (`path/not_found` → NotFound, `path/conflict/*` → Conflict, `path/insufficient_space` → QuotaExceeded, `expired_access_token`/`invalid_access_token` → Auth); 401 → Auth, 429 → RateLimited (`Retry-After` and `error.retry_after` both read), 5xx → Unavailable; `upload_session/*` `not_found`/`closed`/`incorrect_offset` handled by the session (see below).
- Every `PutAsync`/`WritePartAsync` reads `content` to a zero-length read and sets `ProviderHashKind` whenever it sets `ProviderHash` (ADR-0016). OneDrive: `quickxor` on a business/documentLibrary drive, `sha256` on a personal one (see the drive-probe ruling); Dropbox: `dropbox`. Neither sets `UnorderedParts`. Neither sets `CaseSensitive`. OneDrive sets the new `RequiresUploadLength`.
- Resumable fragments: OneDrive multiples of 320 KiB except the completing one, ≤ 60 MiB per request, strictly sequential; Dropbox appends ≤ 150 MiB, strictly sequential, no alignment. Body-carrying requests are never retried inside the adapter (the caller's stream is forward-only); initiates, probes, status reads and aborts are.
- Live tests skip with `Assert.Skip` when their variable is unset and never run in CI; scripted-handler tests carry the protocol edge cases. Commit messages `M10.<step>: <what>` with the session trailers; implementers stage only their own paths by name.

## Carried into M10 (from the M9 close-out — `docs/IMPLEMENTATION_PLAN.md` M10)

These are Task 1. They are listed here because the M10 final review has to be able to check them off:

1. The S3 presigned `X-Amz-Signature` reaches the access log (`RequestPathRedactionEnricher` redacts by value only under `/s/`).
2. `/s/{token}` can still answer something other than the uniform `404 share not found` (`BlobNotFoundException`, `NotFoundException` for a missing partition, a 502 from an adapter `StorageException`).
3. The M9 whole-branch review's "carry" list: whole-row `ShareRepository.UpdateAsync`; `ShareToken`/`ApiKeyFormat` mirroring; the `InMemoryIndex` cursor split; `ShareLockout`'s sweep threshold and `Count` cost; `ShareService.ListAsync` N+1; the missing log-readback test; `/s/a/b` enricher over-redaction; `Math.Max(1, …)` in the limiter; the duplicated 304/416 blocks; `Task.Delay(50)` in the revoke test; `POST /v1/partitions` answering `201`; and the intermittent `JobsApiTests.An_enqueued_job_appears_in_the_list_with_its_params_and_progress` (an M8 progress race).
4. `CapturingLogSink.Shared` loses a host's own log lines under full-suite parallelism (`UseSerilog` reassigns the global `Log.Logger` per host build, `PspsServer.cs:110`); `tests/Psps.Server.Tests/Hosting/TrustedProxyWarningTests.cs` reads back the same way and must be re-checked with the fix.

M7/M8 residuals not in that list stay deferred; the M10 final review re-triages them.

## Existing code the tasks build on (read these, do not re-derive)

- `src/Psps.Adapters.GoogleDrive/*` — the structural template for both new adapters, file for file: `GoogleDriveAdapterFactory` (`ProviderKind`, `ConfigSchema` with `Secret:` fields, `ValidateConfig`, `CreateAsync`), `GoogleDriveConfig.Parse` (throws `StorageException` naming only field NAMES, falls back to `providers.<kind>.*`), `GoogleDriveClient` (authenticated client, library retries off), `GoogleDrivePipeline` (retry OUTSIDE limiter+breaker; `IsProviderFailure`; `Dispose` gives the limiter back; `ObjectDisposedException` afterwards), `GoogleDriveErrors` (`Map`, `MapResponse`, `MapSessionResponse`, `FromResponseAsync`, `IsRetryable`, `PermanentAuthKey`, `Scrub`/`SafeInner` credential handling), `GoogleDriveRefs`, `GoogleDriveBodyStream` (forward-only, length-enforcing, hashing pass-through, `Translate`, `DrainAsync`), `GoogleDriveResponseStream` (dispose releases the response), `ChunkAligner` (tail buffer + skip-ahead), `KeyedAsyncLock`, `GoogleDriveUploadSession` (private ctor + static `BeginAsync`/`Resume`, versioned `{"v":1,…}` state, probe rewind, adopted completion, narrowing `RewindAsync`), `GoogleDriveAdapter.{cs,Listing.cs,Upload.cs}`, `GoogleDriveOAuthFlow`.
- `src/Psps.Core/Abstractions/Storage/*` — `IStorageAdapter`, `IUploadSession` (incl. the `RewindAsync` contract), `AdapterCapabilities`, `StorageExceptions` (incl. `StorageSessionLostException`), `ConfigSchema`/`ConfigField`, `PartitionConfig` (already decrypted), `StorageRecords` (`ObjectInfo`, `PutResult`, `TransferResult`, `PutOptions`, `QuotaInfo`, `HealthResult`), `IOAuthFlow` + `OAuthRecords`.
- `src/Psps.Core/Services/` — `OAuthClientResolver` (already knows OneDrive/Dropbox register only a public identifier), `OAuthStateStore`, `PartitionService.OAuth.cs` (`BeginOAuthAsync`, `AddWithOAuthAsync`, `BeginReauthAsync`, `CompleteReauthAsync`), `UploadPreparer` (`PrepareAsync` candidate loop, `PrepareOneAsync`, `RecordFailureAsync`), `PlacementService`, `HealthService`, `BlobService.MoveHolderAsync`.
- `src/Psps.Core/Hashing/` — `QuickXorHash` (rclone's 70 vectors already pinned), `DropboxContentHash`, `IncrementalMd5`, `IncrementalSha256`, `ProviderHasher`, `ProviderHashKinds`.
- `src/Psps.Server/PspsServer.cs:215` (factory + limiter registration), `src/Psps.Cli/Commands/PartitionCommands.cs` (`BuildAddGdrive`, `BuildReauth`, `AuthoriseAsync`, `NoBrowserOption`, the `PSPS_GDRIVE_CLIENT_SECRET` env convention), `src/Psps.Cli/OAuth/LoopbackListener.cs`.
- Tests: `tests/Psps.Adapters.Contract/StorageAdapterContractTests.cs` (33 facts; hooks `CreateAdapterAsync`, `ReadRawAsync`, `ConfiguredCapacityBytes`, `MinNonFinalPartSize`, `ResumablePartsForProvider`), `tests/Psps.Adapters.Contract/GoogleDrive/ScriptedHandler.cs` + `GoogleDriveTestClient.cs`, `tests/Psps.Adapters.Live/GoogleDrive/GdriveLiveContractTests.cs` (the live-suite template, env-gating included), `tests/Psps.Server.Tests/Cli/PartitionAddGdriveTests.cs`, `tests/Psps.Server.Tests/Fakes/FakeOAuthFlow.cs`, `tests/Psps.Server.Tests/PspsFactory.cs`.
- `docs/providers/gdrive.md` — the provider-doc template (OAuth client creation, scopes, settings, CLI, limits, what is and is not stored, the manual scenario procedure, live-run commands).

## Shared contracts (defined once here; tasks reference them)

### Core changes (Tasks 2 and 3)

```csharp
// Psps.Core.Abstractions.Storage — PKCE for public OAuth clients (Task 2, ADR-0022)
public sealed record OAuthStart(string AuthorizationUrl, string State, string? FlowState = null);
//   FlowState is the PKCE code_verifier (or any provider-private value). It is stored with the pending flow
//   on the SERVER and never leaves it: PartitionService returns `start with { FlowState = null }` to the API.
public sealed record OAuthClientCredentials(string ClientId, string? ClientSecret);   // null for a public client
public interface IOAuthFlow
{
    string ProviderKind { get; }
    /// False for a provider whose desktop application registers no secret (OneDrive, Dropbox): the resolver
    /// then accepts a client id alone instead of refusing with a ValidationException.
    bool RequiresClientSecret => true;
    OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state);
    Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct);
}
public sealed record PendingOAuth(…, string? FlowState, …);        // one more field, carried through OAuthStateStore
internal sealed class OAuthClientResolver { public OAuthClientCredentials Resolve(string providerKind, JsonObject? config, bool secretRequired); }

// Psps.Core.Auth — the refresh-token half of RFC 6749, shared by both new adapters (Task 2)
public sealed class RefreshTokenSource : IDisposable
{
    // ctor(HttpClient http, Uri tokenEndpoint, string clientId, string? clientSecret, string refreshToken,
    //      IReadOnlyDictionary<string,string>? extraParameters, Func<Exception,string,StorageException> map, IClock clock)
    public ValueTask<string> GetAccessTokenAsync(CancellationToken ct);   // cached; refreshed 60 s before expiry; one refresh at a time (SemaphoreSlim)
    public void Invalidate();                                             // called on a 401 so the next call re-mints
}
// A refusal is mapped by the owning adapter's error mapper; `invalid_grant` carries the permanent-auth marker
// so HealthService flips the partition to unreachable(authFailure) on the first failed sweep (FS §4.3).

// Psps.Core.Upload — moved out of Psps.Adapters.GoogleDrive, unchanged behaviour (Task 3)
public sealed class ChunkAligner { … }      // ctor(carried, content, contentLength, skip, alignment, chunkSize)
public sealed class KeyedAsyncLock { … }

// Psps.Core.Abstractions.Storage — placement (Task 3, ADR-0023)
[Flags] public enum AdapterCapabilities { …, CaseSensitive = 1 << 10, RequiresUploadLength = 1 << 11 }
```

`UploadPreparer.PrepareOneAsync` gains two guards, both after the adapter is in hand:

- **`RequiresUploadLength`** — when `request.Size is null` and the candidate's adapter sets the flag, the candidate is *skipped* with the rejection reason `"provider requires a declared upload size"` and the loop continues; when every candidate is skipped the existing `InsufficientStorageException` (`507`) carries the reasons. It is a placement filter, not a failure, exactly like the free-space filter of FS §5.4 step 4 — with one difference the executor must honour: an **explicit** `X-Psps-Partition` override that names such a partition has no fallback, so it surfaces as `507` naming the partition and the reason.
- **Case-insensitive siblings** — when the candidate's adapter does NOT set `CaseSensitive`, `StatAsync(request.Path.ToProviderPath())` runs before the folder is handed over; an object whose returned `ObjectInfo.Path.Name` equals the wanted name ignoring case but differs ordinally is a `ConflictException` (`409`, message: "a file differing only in case already exists on this partition"). It is a client error, not a fallback candidate, so it throws. This makes `ObjectInfo.Path` load-bearing: **an adapter without `CaseSensitive` MUST report the provider's own spelling** in `ObjectInfo.Path`, not the caller's — a new sentence in DS §5 and a new fact in the contract suite.

### OneDrive adapter surface (Tasks 4–6)

```csharp
// Psps.Adapters.OneDrive (internal types visible to Psps.Adapters.Contract, Psps.Adapters.Live, Psps.Server.Tests)
public sealed class OneDriveAdapterFactory(IPspsSettings settings, ILoggerFactory loggers, IHttpClientFactory http) : IStorageAdapterFactory
{  ProviderKind = "onedrive"; ConfigSchema = [clientId (optional), clientSecret (optional, Secret), refreshToken (required, Secret), driveId (optional), driveType (optional), accountEmail (optional), tenant (optional, default "common")]; OAuth = new OneDriveOAuthFlow(); ValidateConfig: driveId matches ^[A-Za-z0-9!._-]{6,}$, driveType ∈ {personal,business,documentLibrary}; CreateAsync builds the client and RESOLVES THE DRIVE (below). }
internal sealed record OneDriveConfig(string ClientId, string? ClientSecret, string RefreshToken, string? DriveId, string? DriveType, string? AccountEmail, string Tenant) { static Parse(JsonObject, OnedriveOptions fallback) }
internal sealed class OneDriveClient : IDisposable   // HttpClient + RefreshTokenSource; BaseUri https://graph.microsoft.com/v1.0; DriveRoot => driveId is null ? "/me/drive" : $"/drives/{driveId}"; ItemByPath(path) => $"{DriveRoot}/root:/{escaped}"; ItemById(id) => $"{DriveRoot}/items/{id}"; SendAsync adds the bearer token, retries ONCE after Invalidate() on a 401 for a request without a body
internal sealed class OneDrivePipeline : IDisposable // retry( concurrency(4, queue 64)( breaker(5/60 s)( call ) ) ), MaxAttempts 6, 500 ms → 60 s jittered, PLUS a DelayGenerator that prefers the Retry-After seconds a mapped StorageRateLimitedException/StorageUnavailableException carries in Exception.Data[OneDriveErrors.RetryAfterKey]
internal sealed record OneDriveResilienceOptions(…) { static Default }        // same shape and numbers as Drive's
internal static class OneDriveErrors { Map, MapResponse, MapSessionResponse, FromResponseAsync, FromSessionResponseAsync, IsRetryable, PermanentAuthKey, RetryAfterKey, Scrub }
internal static class OneDriveRefs { ToRef(string itemId) => {"id":"…"}; FromRef(ProviderRef) }
internal sealed partial class OneDriveAdapter : IStorageAdapter  // + .Listing.cs, .Upload.cs
internal sealed class OneDriveUploadSession : IUploadSession
internal sealed record OneDriveLimits(long SimpleMax, long FragmentAlignment, long FragmentSize, int PageSize, TimeSpan CopyPollInterval, int CopyPollAttempts) { static Default = (4 MiB, 320 KiB, 10 MiB, 200, 1 s, 120) }   // a record so tests can shrink it, as GoogleDriveLimits is
```

Capabilities: `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | PreservesMtime | RequiresUploadLength` plus `ProviderQuickXor` (business/documentLibrary) or `ProviderSha256` (personal). No `CaseSensitive`, no `UnorderedParts`.

Operation mapping (DS §7.4), one per contract method. Paths are Graph path addressing (`/root:/ps-ps/a/b.txt:`), refs are item ids, so a ref survives a move — there is **no folder-id cache**; that is the one piece of the Drive adapter that does not carry over.

| Method | Graph call |
|---|---|
| `CheckHealthAsync` | `GET {DriveRoot}?$select=id,driveType,quota,owner`, **no retry**; `StorageAuthException` propagates, every other `StorageException` → `HealthResult(false, error)` (the Drive/S3 rule, FS §4.3) |
| `GetQuotaAsync` | the same call → `quota.total`, `quota.used` (both nullable) |
| `StatAsync` | `GET {ItemByPath}?$select=id,name,size,lastModifiedDateTime,fileSystemInfo,file,folder,eTag` → `ObjectInfo` with the **provider's own `name`** in the path; 404 → null |
| `ListAsync` | `GET {ItemByPath}:/children?$top=200&$select=…` paged by `@odata.nextLink`, sorted ordinal **in memory** per folder (Graph's order is unspecified and locale-ish), recursive = depth-first |
| `OpenReadAsync` | `GET {ItemById}/content` with `Range`, **auto-redirect off**: the 302's `Location` is fetched with a bare request carrying the `Range` but no `Authorization` (the pre-authenticated URL refuses one); the stream wraps the response |
| `PutAsync` ≤ 4 MiB | `PUT {ItemByPath}:/content?@microsoft.graph.conflictBehavior=replace`, body = the caller's stream through the hashing `OneDriveBodyStream`; the response is the driveItem, whose `file.hashes` gives the provider hash (checked against the in-flight hash of the same kind when the drive reports one) |
| `PutAsync` > 4 MiB | one internally-driven `OneDriveUploadSession` (Task 5) |
| `MoveAsync` | `PATCH {ItemById}` `{parentReference:{path|id}, name, "@microsoft.graph.conflictBehavior":"replace"}`; `nameAlreadyExists` → stat the destination: a FOLDER refuses with a `StorageException` (ADR-0021 authorises clearing a name, never a subtree), a file is deleted and the PATCH retried once |
| `CopyAsync` | `POST {ItemById}/copy` `{parentReference, name}` → `202` + `Location` monitor URL; poll (unauthenticated GET, `CopyPollInterval`, `CopyPollAttempts`) until `status: completed` → `resourceId`; `failed` → `StorageException`; exhausting the attempts → `StorageUnavailableException`. Destination cleared exactly as `MoveAsync` does |
| `DeleteAsync` | `DELETE {ItemById}`; 404 → success (OneDrive's own recycle bin keeps a copy — documented, not relied on) |
| `EnsureFolderAsync` | walk the segments: `POST {parent}/children` `{name, folder:{}, "@microsoft.graph.conflictBehavior":"fail"}`, `nameAlreadyExists` → success (Graph itself serialises the race; no per-path lock is needed) |
| `DeleteFolderIfEmptyAsync` | `GET {ItemByPath}:/children?$top=1`; empty → `DELETE`; never throws |

### OneDrive resumable session (Task 5)

```csharp
// state JSON {"v":1,"url":"<uploadUrl>","path":"…","sent":<committed>,"tail":"<base64, < 320 KiB>","total":<long>,"contentType":"…","mtime":"…","nextPart":<int>,"skip":<long>,"item":<driveItem json|null>}
// Begin: POST {ItemByPath}:/createUploadSession {item:{"@microsoft.graph.conflictBehavior":"replace", name, fileSystemInfo:{lastModifiedDateTime}}} → uploadUrl.
//        totalLength is REQUIRED: a null one throws StorageNotSupportedException before any request (Graph's
//        Content-Range must carry the total on every fragment). Placement keeps such uploads away (Task 3).
// WritePart(n, content, length): ChunkAligner over (tail + content) with alignment 320 KiB, chunk ≤ 10 MiB;
//        each chunk is PUT to uploadUrl with Content-Range: bytes <sent>-<end>/<total> and NO Authorization
//        header; 202 + nextExpectedRanges continues; 200/201 with a driveItem means the object completed on
//        this fragment (the total landed exactly on a chunk boundary) → the item is ADOPTED into the state
//        and CompleteAsync returns it without another request; 404/410 → StorageSessionLostException;
//        416 → the provider already holds these bytes, reconciled by the next Rewind.
// Rewind(bytesAccepted, nextPart): GET uploadUrl → {nextExpectedRanges:["<committed>-"]}; committed == sent → ok;
//        committed > sent → skip = committed − sent (the ADR-0017 crash window, closed the way Drive closes it);
//        committed < sent → StorageException; 404/410 → StorageSessionLostException; a boundary other than the
//        serialised one → StorageException (narrowing, as S3 and Drive).
// Complete: PUT the tail with Content-Range: bytes <sent>-<sent+tail-1>/<total> → 200/201 driveItem →
//        PutResult(ref, size, md5: null, sha256: personal drives' sha256Hash, providerHash, ETag, kind);
//        an adopted item short-circuits it; a zero-byte upload completes with a single empty PUT.
// Abort: DELETE uploadUrl (best effort). Serialize/Resume: as above, v == 1, a corrupt state → StorageException.
```

### Dropbox adapter surface (Tasks 7–9)

```csharp
public sealed class DropboxAdapterFactory(IPspsSettings settings, ILoggerFactory loggers, IHttpClientFactory http) : IStorageAdapterFactory
{  ProviderKind = "dropbox"; ConfigSchema = [appKey (optional), appSecret (optional, Secret), refreshToken (required, Secret), accountEmail (optional)]; OAuth = new DropboxOAuthFlow(); CreateAsync builds the client. }
internal sealed record DropboxConfig(string AppKey, string? AppSecret, string RefreshToken, string? AccountEmail) { static Parse(JsonObject, DropboxOptions fallback) }
internal sealed class DropboxClient : IDisposable   // RefreshTokenSource over https://api.dropboxapi.com/oauth2/token; Rpc(endpoint) => https://api.dropboxapi.com/2/<endpoint>; Content(endpoint) => https://content.dropboxapi.com/2/<endpoint>; ArgHeader(JsonObject) writes Dropbox-API-Arg as ASCII-escaped JSON (non-ASCII MUST be \uXXXX — Dropbox rejects raw UTF-8 in a header)
internal sealed class DropboxPipeline : IDisposable // same shape as OneDrive's, Retry-After preferred
internal static class DropboxErrors { Map, MapResponse (reads error_summary/.tag), FromResponseAsync, IsRetryable, PermanentAuthKey, RetryAfterKey, Scrub }
internal static class DropboxPaths { ToApiPath(ProviderPath) => "" for the root else "/" + segments; FromApiPath(string pathDisplay) }
internal sealed partial class DropboxAdapter : IStorageAdapter  // + .Listing.cs, .Upload.cs
internal sealed class DropboxUploadSession : IUploadSession
internal sealed record DropboxLimits(long SingleShotMax, long AppendMax, int PageSize) { static Default = (150 MiB, 150 MiB, 2000) }
```

Capabilities: `ServerSideMove | ServerSideCopy | ReportsQuota | RangeRead | ProviderDropboxHash | PreservesMtime`. No `CaseSensitive`, no `UnorderedParts`, **no** `RequiresUploadLength` (an upload session needs no declared total).

| Method | Dropbox call |
|---|---|
| `CheckHealthAsync` | `POST users/get_space_usage` (RPC), **no retry**, same throw/report split as Drive; the quota comes back with it |
| `GetQuotaAsync` | the same → `allocation.allocated` (individual) or `allocation.allocated` under `team`, and `used` |
| `StatAsync` | `POST files/get_metadata {path}` → size, `client_modified`, `content_hash`, `path_display` (**the provider's spelling**, which the case guard needs); `path/not_found` → null |
| `ListAsync` | `files/list_folder {path, recursive, limit: 2000}` + `files/list_folder/continue {cursor}`; ordinal sort in memory per folder; recursive uses Dropbox's own `recursive: true` and re-roots the paths |
| `OpenReadAsync` | `POST files/download` (content host) with `Dropbox-API-Arg` and a `Range` header; response stream wrapped |
| `PutAsync` ≤ 150 MiB | `POST files/upload` with `{path, mode:"overwrite", autorename:false, client_modified, mute:true, strict_conflict:false}`, body streamed and hashed in flight; the response's `content_hash` is checked against the in-flight Dropbox hash |
| `PutAsync` > 150 MiB | one internally-driven `DropboxUploadSession` |
| `MoveAsync` | `files/move_v2 {from_path, to_path, autorename:false}`; `to/conflict/file` → delete the destination and retry once; `to/conflict/folder` → refuse (ADR-0021) |
| `CopyAsync` | `files/copy_v2`, destination cleared the same way; Dropbox stamps the copy's `client_modified` from the source, so nothing extra is needed |
| `DeleteAsync` | `files/delete_v2`; `path_lookup/not_found` → success (the object lands in Dropbox's own trash — documented) |
| `EnsureFolderAsync` | `files/create_folder_v2 {path, autorename:false}` per missing level; `path/conflict/folder` → success |
| `DeleteFolderIfEmptyAsync` | `files/list_folder {path, limit:1}`; empty → `files/delete_v2`; never throws |

### Dropbox resumable session (Task 8)

```csharp
// state JSON {"v":1,"sessionId":"…","path":"…","offset":<committed>,"total":<long?>,"mtime":"…","nextPart":<int>,"skip":<long>}
// Begin:    POST files/upload_session/start {close:false} with an EMPTY body → session_id (offset 0).
// WritePart: one or more files/upload_session/append_v2 {cursor:{session_id, offset}, close:false}, each ≤ 150 MiB,
//            bodies streamed from the caller's stream through the hashing body stream; `skip` bytes are read and
//            discarded first (Core still hashes them). incorrect_offset → see Rewind. closed → StorageSessionLostException.
// Rewind:    a zero-byte append_v2 at the recorded offset: success → confirmed; `incorrect_offset` carries
//            `correct_offset` → ahead means skip = correct − recorded (ADR-0017 window), behind is a StorageException;
//            `not_found`/`closed` → StorageSessionLostException.
// Complete:  files/upload_session/finish {cursor, commit:{path, mode:"overwrite", autorename:false, client_modified, mute:true}}
//            → the file metadata → PutResult(ref = {"id":"id:…"}, size, providerHash = content_hash, kind "dropbox").
// Abort:     nothing to call (Dropbox expires an idle session after 48 h); the state is marked finished.
```

**Dropbox `ProviderRef`** is `{"id":"id:AAAA…"}` — Dropbox file ids survive moves and renames exactly as Drive's and OneDrive's do, and every endpoint that takes a `path` also takes an `id:` string. A path-shaped ref would break the moment something moved.

---

## Task 1: the M9 carry-ins

**Files:**
- Modify: `src/Psps.Server/Logging/RequestPathRedactionEnricher.cs` (+ the presigned-query redaction), `src/Psps.Server/Api/Share/SharePublicEndpoints.cs` (the uniform-404 catch), `src/Psps.Core/Services/ShareService.cs` (`ListAsync` N+1), `src/Psps.Index/Repositories/ShareRepository.cs` (targeted update), `src/Psps.Core/Security/ShareToken.cs` + `ApiKeyFormat.cs` (share the base32/entropy helper), `src/Psps.Index/InMemoryIndex/*` (cursor split), `src/Psps.Server/Api/Share/ShareLockout.cs` (sweep threshold + `Count`), `src/Psps.Server/Api/Rest/PartitionsEndpoints.cs` (`201` → the FS §13 status), the two duplicated 304/416 blocks in `ContentStreaming`, `src/Psps.Server/Api/Share/ShareRateLimiting.cs` (`Math.Max(1, …)`), `tests/Psps.Server.Tests/Logging/CapturingLogSink.cs` (per-host sink), `tests/Psps.Server.Tests/Hosting/TrustedProxyWarningTests.cs`, `tests/Psps.Server.Tests/Api/SharesApiTests.cs` (`Task.Delay(50)`), `tests/Psps.Server.Tests/Api/JobsApiTests.cs` (the progress race)
- Test: one new fact per behavioural item (the presigned redaction, the uniform 404, the log-readback) plus the existing suites re-run

**Interfaces:** Produces nothing new. This task exists so the rest of M10 starts on a clean carry list.

- [ ] **Step 1: presigned signatures.** Failing test in `tests/Psps.Server.Tests/Logging/`: a request to `/{bucket}/{key}?X-Amz-Algorithm=…&X-Amz-Signature=<canary>` writes an access-log line containing neither the signature nor `X-Amz-Credential`'s key id. Implement in `RequestPathRedactionEnricher` by redacting the VALUE of any query parameter named `X-Amz-Signature`, `X-Amz-Credential`, `X-Amz-Security-Token` (ordinal-ignore-case) wherever it appears — not only under `/s/` — and keep the existing share-token behaviour. Fix the `/s/a/b` over-redaction in the same pass (only the first segment after `/s/` is a token).
- [ ] **Step 2: uniform 404 on the public share route.** Failing tests: with a share whose blob row is missing, and one whose partition row is missing, `GET /s/{token}` answers exactly the same `404 share not found` body as an unknown token, with the two security headers; a partition the adapter reports unavailable still answers `503`. Implement one `catch (PspsException ex) when (IsDeadEnd(ex))` in `SharePublicEndpoints.ServeAsync` that re-throws the deliberate `503` and turns `BlobNotFoundException`/`NotFoundException` into the `GoneMessage` 404.
- [ ] **Step 3: the capturing log sink.** Failing test: two `PspsFactory` hosts built in one process, each logging a distinctive line, and each host's own capture sees only its own. Implement by giving each host its own sink instance (keyed by the factory, registered through the configure hook) instead of `CapturingLogSink.Shared`; re-check `TrustedProxyWarningTests` reads back through the new shape, and give its positive case a unique `publicUrl`.
- [ ] **Step 4: the remaining carry list** (each its own commit-sized change, all in this task): `ShareRepository.UpdateAsync` writes only the columns that changed; `ShareToken` and `ApiKeyFormat` share one helper; the `InMemoryIndex` cursor split; `ShareLockout`'s sweep threshold and the `Count` cost; `ShareService.ListAsync`'s N+1 (one repository call, not one per share); the missing log-readback test; the limiter's `Math.Max(1, …)` floor documented or removed; the duplicated 304/416 blocks folded into one helper; the revoke test's `Task.Delay(50)` replaced by the fake clock; `POST /v1/partitions`'s status code checked against FS §13 and made to match; `JobsApiTests.An_enqueued_job_appears_…` made deterministic (assert on the row, not the sweep).
- [ ] **Step 5: gate; commit** `M10.1: the M9 carry-ins — presigned-signature redaction, a uniform 404 on /s/{token}, a per-host log sink, and the small review carries`.

---

## Task 2: OAuth for public clients (PKCE) and the shared refresh-token source

**Files:**
- Create: `src/Psps.Core/Auth/RefreshTokenSource.cs`, `src/Psps.Core/Auth/PkceChallenge.cs` (`Create()` → `(Verifier, Challenge)`; verifier = 32 random bytes base64url, challenge = base64url(SHA-256(verifier))), `docs/adr/0022-pkce-for-public-oauth-clients.md`, `tests/Psps.Core.Tests/Auth/RefreshTokenSourceTests.cs`, `tests/Psps.Core.Tests/Auth/PkceChallengeTests.cs`
- Modify: `src/Psps.Core/Abstractions/Storage/OAuthRecords.cs` (`OAuthStart.FlowState`, nullable `ClientSecret`), `IOAuthFlow.cs` (`RequiresClientSecret`, the `flowState` parameter), `src/Psps.Core/Services/OAuthStateStore.cs` (`PendingOAuth.FlowState`), `src/Psps.Core/Services/OAuthClientResolver.cs` (`secretRequired`), `src/Psps.Core/Services/PartitionService.OAuth.cs` (store the flow state, strip it from what is returned, pass it to the exchange), `src/Psps.Adapters.GoogleDrive/GoogleDriveOAuthFlow.cs` (the new signature; ignores `flowState`), `tests/Psps.Server.Tests/Fakes/FakeOAuthFlow.cs`, `docs/DESIGN_SPEC.md` §7.3 ("Server-mediated OAuth" — PKCE, public clients), `docs/FUNCTIONAL_SPEC.md` §18 (`providers.onedrive.clientId`, `providers.dropbox.appKey` need no secret)
- Move: `tests/Psps.Adapters.Contract/GoogleDrive/ScriptedHandler.cs` → `tests/Psps.Adapters.Contract/Http/ScriptedHandler.cs` (namespace `Psps.Adapters.Contract.Http`; the Google-specific `ScriptedHttpClientFactory` stays behind in the `GoogleDrive` folder)
- Test: `tests/Psps.Core.Tests/Services/PartitionServiceOAuthTests.cs` (+ PKCE facts), `tests/Psps.Server.Tests/Api/PartitionOAuthTests.cs` (+ the no-verifier-on-the-wire fact)

**Interfaces:** Produces `OAuthStart.FlowState`, `IOAuthFlow.RequiresClientSecret`, the five-argument `ExchangeCodeAsync`, `RefreshTokenSource`, `PkceChallenge`, `Psps.Adapters.Contract.Http.ScriptedHandler`. Consumes the M7 OAuth plumbing.

- [ ] **Step 1: failing PKCE tests.** `PkceChallengeTests`: the verifier is 43 characters of the unreserved set and differs per call; the challenge is `base64url(SHA256(verifier))` without padding (one hard-coded RFC 7636 appendix-B vector). `PartitionServiceOAuthTests`: a flow whose `IOAuthFlow` returns a `FlowState` gets it back in `ExchangeCodeAsync`; `BeginOAuthAsync`'s return value carries `FlowState == null`; a provider with `RequiresClientSecret == false` and only `providers.onedrive.clientId` configured starts a flow instead of throwing; one with `RequiresClientSecret == true` and no secret still throws naming the setting key.
- [ ] **Step 2: implement** the record and interface changes, the resolver's `secretRequired`, the state store's extra field, and `PartitionService.OAuth.cs`'s handling (`start with { FlowState = null }` before it returns; the pending entry keeps the verifier). Update `GoogleDriveOAuthFlow` and `FakeOAuthFlow` to the new signature.
- [ ] **Step 3: failing REST fact.** `POST /v1/partitions/oauth/start` for a fake public-client provider answers `{state, authorizationUrl}` whose JSON contains neither the verifier nor any property beyond those two (assert on the raw body), and the authorisation URL carries `code_challenge_method=S256`. Implement (the DTO simply has no field for it — the fact is the guard against one being added).
- [ ] **Step 4: failing `RefreshTokenSource` tests** over a scripted handler: the first call posts `grant_type=refresh_token` with the client id (and the secret only when one was given) and caches the token; a second call within the expiry window issues no request; a call inside the 60 s pre-expiry window refreshes; sixteen concurrent callers cause exactly one token request; `Invalidate()` forces the next call to re-mint; a refusal is mapped through the injected mapper and an `invalid_grant` refusal carries the permanent marker; a rotated refresh token in the response replaces the stored one for subsequent refreshes.
- [ ] **Step 5: implement `RefreshTokenSource`**; move `ScriptedHandler`; gate; commit `M10.2: PKCE and public OAuth clients, a shared refresh-token source, provider-neutral scripted handler`.

---

## Task 3: placement for providers that need a declared size, the case-insensitive sibling guard, shared upload helpers

**Files:**
- Create: `docs/adr/0023-declared-upload-size-is-a-placement-filter.md`, `tests/Psps.Core.Tests/Services/UploadPreparerCapabilityTests.cs`
- Move: `src/Psps.Adapters.GoogleDrive/ChunkAligner.cs` → `src/Psps.Core/Upload/ChunkAligner.cs` (public, namespace `Psps.Core.Upload`), `KeyedAsyncLock.cs` → `src/Psps.Core/Upload/KeyedAsyncLock.cs`; `tests/Psps.Adapters.Contract/GoogleDrive/ChunkAlignerTests.cs` → `tests/Psps.Core.Tests/Upload/ChunkAlignerTests.cs`
- Modify: `src/Psps.Core/Abstractions/Storage/AdapterCapabilities.cs` (`RequiresUploadLength`), `src/Psps.Core/Services/UploadPreparer.cs` (both guards), `src/Psps.Core/Services/PlacementService.cs` (the rejection reason wording only, if it owns the vocabulary), `src/Psps.Adapters.GoogleDrive/*` (the two `using`s), `tests/Psps.Adapters.Contract/StorageAdapterContractTests.cs` (the provider-spelling fact), `docs/FUNCTIONAL_SPEC.md` §5.4 step 4a + §5.5, `docs/DESIGN_SPEC.md` §5 (the `ObjectInfo.Path` spelling rule), §5.1 (two new table rows), §7.4/§7.5
- Test: `tests/Psps.Core.Tests/Services/UploadPreparerCapabilityTests.cs`, `tests/Psps.Server.Tests/Api/UploadsUnknownSizeTests.cs`

**Interfaces:** Produces `AdapterCapabilities.RequiresUploadLength`, the two `UploadPreparer` guards, `Psps.Core.Upload.ChunkAligner`/`KeyedAsyncLock`, and the contract fact every case-insensitive adapter must satisfy. Consumed by Tasks 4–9.

- [ ] **Step 1: failing placement tests.** With two fake partitions — one whose adapter sets `RequiresUploadLength`, one that does not — `PrepareAsync` with `Size: null` picks the second and the first appears in the decision's rejected list with `"provider requires a declared upload size"`; with `Size: 10` it picks whichever placement ordered first; when the length-requiring one is the ONLY candidate, `Size: null` throws `InsufficientStorageException` whose `rejected` names it; an explicit `X-Psps-Partition` override naming it with an unknown size does the same (no silent fallback). Server-level: `CreateMultipartUpload` on the S3 surface against such a partition answers `507` with the reason, and `POST /v1/uploads` without `size` likewise.
- [ ] **Step 2: failing case-guard tests.** A fake adapter without `CaseSensitive` whose `StatAsync` reports an object named `Report.txt`: uploading `/docs/report.txt` throws `ConflictException` before the folder is touched, and the REST surface answers `409`; the same adapter WITH `CaseSensitive` set lets it through; an exactly-matching name (a plain overwrite) is not a conflict; a `StorageException` from the guard's stat is treated as a prepare failure (fallback), not as a conflict.
- [ ] **Step 3: implement both guards** in `PrepareOneAsync` (the length filter as a `continue` with a rejection, the case guard as a throw), and add the contract-suite fact: for an adapter that does not set `CaseSensitive`, `StatAsync` of a path whose name differs in case from what was written returns an `ObjectInfo` whose `Path.Name` is the **stored** spelling (skipped, with a reason, for adapters that set the flag).
- [ ] **Step 4: move `ChunkAligner` and `KeyedAsyncLock` into `Psps.Core.Upload`** with no behavioural change (the Drive tests move with them and must still pass unchanged), make them `public`, and re-point the Drive adapter.
- [ ] **Step 5: docs** — FS §5.4 gains step 4a and §5.5 the sentence that a provider needing a declared total is filtered out rather than failing; DS §5 gains the `ObjectInfo.Path` spelling rule and DS §5.1 two rows; ADR-0022 is referenced and ADR-0023 written. Gate; commit `M10.3: a declared-size placement filter, the case-insensitive sibling guard, ChunkAligner and KeyedAsyncLock into Core`.

---

## Task 4: OneDrive adapter — config, client, errors, pipeline, and every non-resumable operation

**Files:**
- Create: `src/Psps.Adapters.OneDrive/OneDriveAdapterFactory.cs`, `OneDriveConfig.cs`, `OneDriveClient.cs`, `OneDrivePipeline.cs`, `OneDriveResilienceOptions.cs`, `OneDriveErrors.cs`, `OneDriveRefs.cs`, `OneDriveLimits.cs`, `OneDriveBodyStream.cs`, `OneDriveResponseStream.cs`, `OneDriveAdapter.cs`, `OneDriveAdapter.Listing.cs`, `GraphJson.cs` (the `driveItem` reader: id, name, size, `lastModifiedDateTime`, `fileSystemInfo.lastModifiedDateTime`, `file.hashes.{quickXorHash,sha1Hash,sha256Hash}`, `folder`, `eTag`)
- Modify: `src/Psps.Adapters.OneDrive/Psps.Adapters.OneDrive.csproj` (+ `Microsoft.Extensions.Http.Resilience`, `Microsoft.Extensions.Logging.Abstractions`, `InternalsVisibleTo` ×3), `src/Psps.Server/PspsServer.cs` (register the factory), `docs/DESIGN_SPEC.md` §7.4 (the drive-probe ruling, the hash-kind rule, the limiter numbers, `Retry-After`)
- Test: `tests/Psps.Adapters.Contract/OneDrive/OneDriveTestClient.cs` (builds the adapter over a scripted handler with a scripted token endpoint), `OneDriveConfigTests.cs`, `OneDriveRefsTests.cs`, `OneDriveErrorMappingTests.cs`, `OneDriveResilienceTests.cs`, `OneDriveListingTests.cs`, `OneDriveOperationsTests.cs`

**Interfaces:** Produces the OneDrive adapter surface above. `BeginUploadAsync`/`ResumeUploadAsync`/`PutAsync` > 4 MiB throw `StorageNotSupportedException` until Task 5.

- [ ] **Step 1: failing config/refs/factory tests.** `Parse` fills `clientId` from the config first then `providers.onedrive.clientId`; a missing `refreshToken` throws naming the field and never quotes a value (canary secret); `tenant` defaults to `common`; `ValidateConfig` rejects a malformed `driveId` and an unknown `driveType`; `ConfigSchema.SecretFieldNames == [clientSecret, refreshToken]`; `ToRef`/`FromRef` round-trip and a foreign ref throws.
- [ ] **Step 2: failing error-mapping theory** over scripted responses: `401 unauthenticated`, `403 accessDenied`, `404 itemNotFound`, `409 nameAlreadyExists`, `423 resourceLocked`, `429 activityLimitReached` (+ `Retry-After: 7` → the exception carries 7 s in `Data[RetryAfterKey]`), `503 serviceNotAvailable` (+ `Retry-After`), `507 insufficientQuota`, a 5xx without a code, a socket failure, a 200 whose body is not JSON, and a token endpoint answering `invalid_grant` → each to its exact subtype, `ProviderStatus`, retryability and permanence marker; a provider message carrying `Bearer …` is dropped whole. `OneDriveResilienceTests`: 503 retried up to `MaxAttempts` then `StorageUnavailableException`; 404 never retried; the breaker opens after five provider failures; a `Retry-After` of 2 s is honoured instead of the jittered ladder (assert with a fake time provider, not wall clock); body-carrying calls are never retried; a full queue → `StorageRateLimitedException`; a disposed pipeline throws `ObjectDisposedException`.
- [ ] **Step 3: implement** config, refs, errors, pipeline, limits and client (the client's 401 handling: `Invalidate()` then one replay for a bodyless request, never for one with a body).
- [ ] **Step 4: failing operations tests** (`OneDriveOperationsTests`, scripted): `CreateAsync` issues one `GET /me/drive?$select=…` and the resulting adapter's capabilities carry `ProviderQuickXor` for `driveType: "business"` and `ProviderSha256` for `"personal"`; a config that already names `driveId` and `driveType` issues NO probe; a probe answering 401 fails `CreateAsync` with `StorageAuthException`. `StatAsync` maps every field and returns the **provider's** name spelling; missing → null. `PutAsync` of 1 MiB issues one `PUT …:/content?@microsoft.graph.conflictBehavior=replace` whose body is byte-for-byte the content, reads the stream to EOF, checks the returned hash against the in-flight one of the same kind, and returns `PutResult` with the right kind; a faulted content stream propagates unchanged. `OpenReadAsync` with a range sends `Range: bytes=10-19`, follows the 302 **without** the `Authorization` header and with the `Range` preserved, and disposing the stream disposes both responses. `MoveAsync` PATCHes with `conflictBehavior: replace`; on `nameAlreadyExists` it stats the destination, deletes a file occupant and retries once, and refuses a folder occupant with no delete at all. `CopyAsync` polls the monitor URL to `completed` and returns the new id; a `failed` status throws; the poll budget exhausting throws `StorageUnavailableException`. `DeleteAsync` 404 → success. `EnsureFolderAsync` creates each missing level and treats `nameAlreadyExists` as success (16 concurrent calls issue at most one create per level and never throw). `DeleteFolderIfEmptyAsync` deletes only when the child page is empty and never throws. `GetQuotaAsync`/`CheckHealthAsync` map `quota.total`/`used`, run without retry, and let `StorageAuthException` propagate while every other failure becomes `HealthResult(false, …)`.
- [ ] **Step 5: failing listing tests.** A folder of 450 children over three `@odata.nextLink` pages yields 450 entries sorted ordinal with folders flagged and the provider's own spelling; recursion is depth-first with full provider paths; `$select` is minimal (assert the query string); an empty or missing folder yields nothing rather than throwing.
- [ ] **Step 6: implement the adapter** (non-resumable operations), register the factory in `PspsServer`, write the DS §7.4 rulings. Gate; commit `M10.4: OneDrive adapter — config, Graph client, error mapping, pipeline with Retry-After, stat/list/read/put/move/copy/delete/folders/quota/health`.

---

## Task 5: OneDrive resumable upload session

**Files:**
- Create: `src/Psps.Adapters.OneDrive/OneDriveUploadSession.cs`, `src/Psps.Adapters.OneDrive/OneDriveAdapter.Upload.cs`
- Modify: `docs/DESIGN_SPEC.md` §6.2 (OneDrive's rewind = `GET uploadUrl` → `nextExpectedRanges`), ADR-0017 (a second provider closes the window the same way)
- Test: `tests/Psps.Adapters.Contract/OneDrive/OneDriveUploadSessionTests.cs`, `OneDriveSessionStateTests.cs`, `OneDriveLargePutTests.cs`

**Interfaces:** Produces the session described above. Consumes `Psps.Core.Upload.ChunkAligner` (Task 3) and `StorageSessionLostException`.

- [ ] **Step 1: failing session tests** (scripted): `BeginUploadAsync` with a null total throws `StorageNotSupportedException` and issues no request; with a total it POSTs `createUploadSession` carrying `conflictBehavior: replace`, the name and `fileSystemInfo.lastModifiedDateTime`, and keeps the `uploadUrl`. `WritePartAsync(1, 5 MiB + 100 000)` sends aligned fragments (`Content-Range: bytes 0-…/<total>`, sizes multiples of 327 680, ≤ 10 MiB, **no `Authorization` header** — assert it), keeps the remainder as the tail, and returns `PartResult`. `Serialize()` round-trips through `ResumeUploadAsync` (`sent`, base64 `tail`, `nextPart`, `total`); a corrupt or tampered state throws; a tail claiming ≥ 320 KiB throws; an out-of-order part number throws. A fragment answering `200` with a driveItem is adopted and `CompleteAsync` returns it with no further request. A `404` on a fragment → `StorageSessionLostException`; a `503` → `StorageUnavailableException` after exactly one attempt (no body retry). `RewindAsync`: `GET uploadUrl` → `nextExpectedRanges: ["<sent>-"]` is a no-op; ahead by 327 680 sets `skip` and the next part forwards only the bytes after it (assert the PUT body and the `Content-Range` start); behind throws; `404` → `StorageSessionLostException`; a boundary other than the serialised one throws. `CompleteAsync` PUTs the tail with the real total and returns the driveItem's size and hash; a zero-byte upload completes with one empty PUT. `AbortAsync` DELETEs the upload URL, ignores a 4xx, and is a no-op the second time.
- [ ] **Step 2: implement the session**, then `OneDriveAdapter.Upload.cs`: `BeginUploadAsync`, `ResumeUploadAsync`, and `PutAsync` above 4 MiB driving one session end to end with an in-flight hash of the drive's own kind (`OneDriveLargePutTests`: a 25 MiB put issues the initiate, two fragments and the completing PUT; the hashes match; the content stream is read to EOF; a mid-stream failure aborts the session and leaves no item).
- [ ] **Step 3: Core mapping check.** With `FaultyAdapterControl`, `PUT /v1/uploads/{id}/parts/{n}` against a session throwing `StorageSessionLostException` answers `410 UploadExpired` and the row is gone (the M7 test already covers the mechanism — extend it only if the OneDrive shape differs).
- [ ] **Step 4: docs; gate; commit** `M10.5: OneDrive resumable upload — 320 KiB fragments, tail buffer, nextExpectedRanges rewind, adopted completion`.

---

## Task 6: OneDrive OAuth flow, CLI, provider doc, live suite

**Files:**
- Create: `src/Psps.Adapters.OneDrive/OneDriveOAuthFlow.cs` (authorize `https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize` with `response_type=code`, `scope=Files.ReadWrite.All offline_access User.Read`, `code_challenge`/`code_challenge_method=S256`, `state`; token exchange at `/oauth2/v2.0/token` with `code_verifier` and the secret only when one was configured; the account email from `GET /me` best-effort, null on any failure), `docs/providers/onedrive.md`, `tests/Psps.Adapters.Contract/OneDrive/OneDriveOAuthFlowTests.cs`, `tests/Psps.Adapters.Live/OneDrive/OneDriveLiveContractTests.cs`, `tests/Psps.Server.Tests/Cli/PartitionAddOnedriveTests.cs`
- Modify: `src/Psps.Cli/Commands/PartitionCommands.cs` (`BuildAddOnedrive`: `--name --root --client-id --client-secret|PSPS_ONEDRIVE_CLIENT_SECRET --drive-id --tenant --no-browser --priority --tag`), `docs/FUNCTIONAL_SPEC.md` §17 (the CLI row), §18 (`providers.onedrive.clientId`), `CLAUDE.md` Commands (the live variable), `docs/IMPLEMENTATION_PLAN.md` (M10 progress)
- Test: the above

- [ ] **Step 1: failing flow tests.** `Start` builds a URL carrying the tenant, the scopes, `code_challenge_method=S256`, the state and the redirect, and returns a `FlowState` that is the verifier; `ExchangeCodeAsync` posts `grant_type=authorization_code`, the code, the verifier and the client id (and no `client_secret` when none was configured), returns the refresh token, and maps a refused code to `StorageAuthException` whose message contains neither the code nor a token; a response without a refresh token throws with the "authorise again" message; the account email is read from `/me` and a failure there yields null rather than throwing.
- [ ] **Step 2: implement the flow** and `BuildAddOnedrive` (the `BuildAddGdrive` shape exactly: loopback listener → `BeginPartitionOAuthAsync` → `AuthoriseAsync` → `AddPartitionWithOAuthAsync`). CLI test: `partition add onedrive --name od --no-browser` against a server with a fake OneDrive-kinded factory prints the URL, completes on the relayed code, and prints the standard `added partition '<name>' (p_…)`.
- [ ] **Step 3: live contract suite.** `OneDriveLiveContractTests : StorageAdapterContractTests` gated on `PSPS_LIVE_ONEDRIVE_CONFIG` (`MinNonFinalPartSize => 320 * 1024`, `ConfiguredCapacityBytes => null`, `ReadRawAsync` through a raw client built from the same config) plus provider facts: the hash kind matches the drive type and equals what Graph reports for the same object; a 25 MiB resumable round-trip; a zero-byte resumable upload; an exact-320-KiB-multiple upload (the adopted-completion path); `GET /me/drive` quota; an unknown-length `BeginUploadAsync` refused. Run it if a live account is available; otherwise report `DONE_WITH_CONCERNS` with the exact command and the clean skips, and the controller records the gap.
- [ ] **Step 4: `docs/providers/onedrive.md`** — registering the application in Entra ID (public client, the loopback redirect URI, "Accounts in any organizational directory and personal Microsoft accounts"), why `Files.ReadWrite.All` and not `Files.ReadWrite`, `offline_access`, the settings (`providers.onedrive.clientId`, per-partition `--client-id`, the optional secret for a confidential client), the config table, `psps partition add onedrive` / `reauth`, the hash-kind difference between personal and business drives and what it means for scrub, the 4 MiB / 320 KiB / 60 MiB upload limits, `Retry-After` throttling, what is and is not stored (no user metadata; the index is the truth), that a delete lands in OneDrive's recycle bin, and the live-run command in both POSIX and PowerShell forms. Gate; commit `M10.6: OneDrive OAuth with PKCE, psps partition add onedrive, live contract suite, docs/providers/onedrive.md`.

---

## Task 7: Dropbox adapter — config, client, errors, pipeline, and every non-resumable operation

**Files:**
- Create: `src/Psps.Adapters.Dropbox/DropboxAdapterFactory.cs`, `DropboxConfig.cs`, `DropboxClient.cs`, `DropboxPipeline.cs`, `DropboxResilienceOptions.cs`, `DropboxErrors.cs`, `DropboxRefs.cs`, `DropboxPaths.cs`, `DropboxLimits.cs`, `DropboxBodyStream.cs`, `DropboxResponseStream.cs`, `DropboxAdapter.cs`, `DropboxAdapter.Listing.cs`, `DropboxJson.cs` (the metadata reader: `.tag`, id, name, `path_display`, size, `client_modified`, `server_modified`, `content_hash`)
- Modify: `src/Psps.Adapters.Dropbox/Psps.Adapters.Dropbox.csproj` (same two packages + `InternalsVisibleTo` ×3), `src/Psps.Server/PspsServer.cs`, `docs/DESIGN_SPEC.md` §7.5 (the ref ruling, `Dropbox-API-Arg` escaping, the limiter numbers, `Retry-After`)
- Test: `tests/Psps.Adapters.Contract/Dropbox/DropboxTestClient.cs`, `DropboxConfigTests.cs`, `DropboxRefsTests.cs`, `DropboxPathsTests.cs`, `DropboxErrorMappingTests.cs`, `DropboxResilienceTests.cs`, `DropboxListingTests.cs`, `DropboxOperationsTests.cs`

**Interfaces:** Produces the Dropbox adapter surface above. The session methods throw `StorageNotSupportedException` until Task 8.

- [ ] **Step 1: failing config/refs/paths tests.** `Parse` falls back to `providers.dropbox.appKey`; a missing refresh token throws naming the field; `ConfigSchema.SecretFieldNames == [appSecret, refreshToken]`; `DropboxPaths.ToApiPath` maps the root to `""` and `a/b` to `/ps-ps/a/b` under a root of `ps-ps`, rejects a path with a trailing space or period (Dropbox refuses them) with a `StorageException` naming the rule, and `FromApiPath` round-trips a `path_display` back to a `ProviderPath`; refs round-trip `{"id":"id:AAA"}`.
- [ ] **Step 2: failing error-mapping theory**: `409` bodies `path/not_found/…`, `path/conflict/file/…`, `path/conflict/folder/…`, `path/insufficient_space/…`, `path/disallowed_name/…`, `too_many_write_operations`, plus `401 expired_access_token`, `401 invalid_access_token`, `403`, `429` with both `Retry-After` and `error.retry_after`, `500`, `503`, a socket failure, and a token endpoint `invalid_grant` → the exact subtypes, statuses, retryability and permanence; `error_summary` is carried as the provider message and a message carrying a token is dropped whole. `DropboxResilienceTests`: the same shape as OneDrive's (retry ladder, no retry on 409, breaker, `Retry-After` honoured, no body retries, full queue, disposed pipeline).
- [ ] **Step 3: implement** config, paths, refs, errors, pipeline, limits and client — including the `Dropbox-API-Arg` ASCII escaping (a fact: a path with `ü` and a quote is escaped to `\uXXXX` and survives the round trip) and the 401 `Invalidate()`-and-replay-once rule.
- [ ] **Step 4: failing operations tests** (scripted): `StatAsync` maps size, `client_modified`, `content_hash` (kind `dropbox`) and the **`path_display` spelling**; `path/not_found` → null. `PutAsync` of 1 MiB posts `files/upload` with `mode: overwrite` and the caller's bytes, reads to EOF, checks the response `content_hash` against the in-flight Dropbox hash and throws on a mismatch. `OpenReadAsync` sends the arg header and a `Range`. `MoveAsync`/`CopyAsync` on a file conflict delete the destination and retry once, refuse a folder conflict without deleting anything, and return the destination's own `content_hash`. `DeleteAsync` treats `not_found` as success. `EnsureFolderAsync` creates each level and treats `path/conflict/folder` as success. `DeleteFolderIfEmptyAsync` never throws. `GetQuotaAsync` maps individual and team allocations; `CheckHealthAsync` runs without retry with the throw/report split.
- [ ] **Step 5: failing listing tests.** 2 500 entries over two `list_folder/continue` pages, ordinal-sorted, folders flagged, `path_display` spelling preserved; recursive listing uses Dropbox's own recursion and re-roots paths correctly; a missing folder yields nothing.
- [ ] **Step 6: implement the adapter**, register the factory, write the DS §7.5 rulings. Gate; commit `M10.7: Dropbox adapter — config, client, error mapping, pipeline with Retry-After, stat/list/read/upload/move/copy/delete/folders/quota/health`.

---

## Task 8: Dropbox upload session

**Files:**
- Create: `src/Psps.Adapters.Dropbox/DropboxUploadSession.cs`, `src/Psps.Adapters.Dropbox/DropboxAdapter.Upload.cs`
- Modify: `docs/DESIGN_SPEC.md` §6.2 (Dropbox's rewind = a zero-byte `append_v2` reading `correct_offset`)
- Test: `tests/Psps.Adapters.Contract/Dropbox/DropboxUploadSessionTests.cs`, `DropboxSessionStateTests.cs`, `DropboxLargePutTests.cs`

- [ ] **Step 1: failing session tests** (scripted): `BeginUploadAsync` with and without a declared total both start a session (no `RequiresUploadLength`); the start posts an empty body and keeps the session id. `WritePartAsync` of 200 MiB issues two `append_v2` calls of ≤ 150 MiB at the right offsets with the caller's bytes; a part whose stream ends early throws and leaves the session at the same boundary; `closed`/`not_found` → `StorageSessionLostException`; `incorrect_offset` on a data append → `StorageException` (Core rewinds, it does not guess). `Serialize`/`Resume` round-trip; a corrupt state throws; an out-of-order part throws. `RewindAsync`: a zero-byte append at the recorded offset succeeding is a no-op; `incorrect_offset` with `correct_offset` ahead sets `skip` and the next part forwards only the bytes after it; behind throws; `not_found` → `StorageSessionLostException`; a boundary other than the serialised one throws. `CompleteAsync` posts `finish` with the commit (`overwrite`, `client_modified`, `autorename:false`), returns the metadata's id, size and `content_hash` as kind `dropbox`, and verifies the size; a zero-byte upload finishes with no append at all. `AbortAsync` is a no-op that marks the state finished (assert no request).
- [ ] **Step 2: implement the session** and `DropboxAdapter.Upload.cs` (`PutAsync` above 150 MiB drives one session; `DropboxLargePutTests`: a 320 MiB put issues start + three appends + finish, the content hash matches, the stream is read to EOF).
- [ ] **Step 3: docs; gate; commit** `M10.8: Dropbox resumable upload — sequential 150 MiB appends, correct_offset rewind, content-hash verification`.

---

## Task 9: Dropbox OAuth flow, CLI, provider doc, live suite, case-insensitivity end to end

**Files:**
- Create: `src/Psps.Adapters.Dropbox/DropboxOAuthFlow.cs` (`https://www.dropbox.com/oauth2/authorize?client_id=&response_type=code&redirect_uri=&state=&token_access_type=offline&code_challenge=&code_challenge_method=S256`; token exchange at `https://api.dropboxapi.com/oauth2/token`; the email from `users/get_current_account`, best effort), `docs/providers/dropbox.md`, `tests/Psps.Adapters.Contract/Dropbox/DropboxOAuthFlowTests.cs`, `tests/Psps.Adapters.Live/Dropbox/DropboxLiveContractTests.cs`, `tests/Psps.Server.Tests/Cli/PartitionAddDropboxTests.cs`
- Modify: `src/Psps.Cli/Commands/PartitionCommands.cs` (`BuildAddDropbox`: `--name --root --app-key --app-secret|PSPS_DROPBOX_APP_SECRET --no-browser --priority --tag`), `docs/FUNCTIONAL_SPEC.md` §17, §18, `CLAUDE.md` Commands

- [ ] **Step 1: failing flow tests** — the same list as Task 6 Step 1, with Dropbox's parameter names (`token_access_type=offline` present; a refused code → `StorageAuthException` naming neither code nor token).
- [ ] **Step 2: implement the flow and `BuildAddDropbox`**, with the CLI test through a fake Dropbox-kinded factory.
- [ ] **Step 3: live contract suite** gated on `PSPS_LIVE_DROPBOX_CONFIG`, plus provider facts: the `content_hash` a put reports equals `DropboxContentHash` over the same bytes and equals what `get_metadata` reports; a 320 MiB resumable round-trip (or 200 MiB if the account is small — say which in the report); a zero-byte upload; **a case-insensitivity fact**: writing `Report.txt` and then asking Core to write `report.txt` on the same partition answers `409` (through the Server harness with a real Dropbox partition, or the scripted stand-in when no live account exists); `users/get_space_usage` quota.
- [ ] **Step 4: `docs/providers/dropbox.md`** — creating the app (scoped app, full Dropbox vs app folder and why ps-ps wants full Dropbox for rescan, the permissions to tick: `files.content.read/write`, `files.metadata.read/write`, `account_info.read`), PKCE and why no secret, `token_access_type=offline` and 4-hour access tokens, the settings and CLI, the 150 MiB limits, `Retry-After`, case-insensitivity and the `409`, that a delete lands in Dropbox's trash, and the live-run command in both shell forms. Gate; commit `M10.9: Dropbox OAuth with PKCE, psps partition add dropbox, live contract suite, docs/providers/dropbox.md`.

---

## Task 10: mixed deployment, `docs/providers/README.md`, milestone record

**Files:**
- Create: `docs/providers/README.md` (the provider matrix and the mixed-deployment runbook)
- Modify: `deploy/docker-compose.yml` (dev profile note: OneDrive/Dropbox partitions are added by hand because they need a browser), `docs/IMPLEMENTATION_PLAN.md` (M10 evidence), this plan's Acceptance table, `docs/DESIGN_SPEC.md` §7.6 (the OneDrive hash-kind rule, if Task 4's live run changed it), `README.md` (the provider list)
- Test: `tests/Psps.Server.Tests/Acceptance/MixedDeploymentTests.cs` — the CI-runnable half: five partitions of four kinds (LocalFs ×2 plus fakes standing in for gdrive/onedrive/dropbox through `AdapterFactoryOverrides`, one of them declaring `RequiresUploadLength` and one case-insensitive), scenarios 1, 2 and 7 driven through the REST API

- [ ] **Step 1: the provider matrix.** `docs/providers/README.md` tabulates, per provider: capabilities, provider hash kind, upload cut-off and chunking, quota source, case sensitivity, whether a declared size is required, what a delete does on the provider, and the live-test variable. It links the four provider docs.
- [ ] **Step 2: the CI half of the mixed deployment.** `MixedDeploymentTests` proves what a fake fleet can prove: an upload of unknown size skips the `RequiresUploadLength` partition (scenario 2's fallback shape), a rule targeting one kind places there and falls back on `507`, `X-Psps-Partition` overrides are honoured, and a `drain` of one partition migrates its blobs with paths and shares unchanged (scenario 7) across providers of different kinds.
- [ ] **Step 3: the manual runbook** in `docs/providers/README.md`: bringing up Drive + R2 + OneDrive + Dropbox + LocalFs, then FS §20 scenarios 1, 2, 3 (rclone) and 7 step by step with the exact commands, and an empty table to record each provider's observed upload and download throughput and the wall-clock of the drain. Run it if live accounts are available; otherwise record the gap.
- [ ] **Step 4: close the milestone.** Fill the Acceptance table below, add the M10 evidence paragraph to `docs/IMPLEMENTATION_PLAN.md` in the M7/M9 style (including the carried-in list from Task 1 and whatever M10 carries into M11), and list the deferred minors. Gate; commit `M10.10: provider matrix, mixed-deployment acceptance, M10 record`.

---

## Acceptance (filled by Task 10)

| Criterion (IP M10) | Evidence |
|---|---|
| OneDrive live contract suite green on one account | **Gap.** `tests/Psps.Adapters.Live/OneDrive/OneDriveLiveContractTests.cs` is written and skips cleanly on `PSPS_LIVE_ONEDRIVE_CONFIG`; no OneDrive account exists in this environment, so it has not been run. Command and JSON shape: `docs/providers/onedrive.md` ("Live verification"). |
| Dropbox live contract suite green on one account | **Gap.** `tests/Psps.Adapters.Live/Dropbox/DropboxLiveContractTests.cs` (plus the live half of `DropboxCaseGuardTests`) is written and skips cleanly on `PSPS_LIVE_DROPBOX_CONFIG`; no Dropbox account exists in this environment, so it has not been run. Command and JSON shape: `docs/providers/dropbox.md` ("Live verification"). |
| Mixed deployment passes FS §20 scenarios 1–3 and 7, with throughput numbers in `docs/providers/README.md` | **Partial.** The CI-runnable half is green: `tests/Psps.Server.Tests/Acceptance/MixedDeploymentTests.cs` (5 facts, five partitions of four kinds — LocalFs ×2 plus `gdrive`/`onedrive`/`dropbox` fakes via `AdapterFactoryOverrides`) proves scenario 1's free-space-descending placement (plus the `X-Psps-Partition` override), scenario 2's shape (a rule's sole target, `507` once full, and the same fallback shape for an unknown-size upload skipping `onedrive-fake`'s `RequiresUploadLength`), and scenario 7 (drain across provider kinds with paths and a pre-existing share unchanged). **Gap:** the live half — real Drive/R2/OneDrive/Dropbox accounts, scenario 3 (rclone) and the throughput table — is not run; no live accounts exist in this environment. The exact procedure and an empty throughput table are in `docs/providers/README.md` ("Manual runbook"). |
| OAuth flows, `partition add onedrive\|dropbox`, `reauth` | **Done**, in CI. `psps partition add onedrive` (`OneDriveOAuthFlow`, ADR-0022, `--tenant`) and `psps partition add dropbox` (`DropboxOAuthFlow`, PKCE, `token_access_type=offline`) both drive the loopback-listener flow against the server's `oauth/start`/`POST /v1/partitions`; `reauth`/`reauth/complete` are covered for both providers (`tests/Psps.Server.Tests/Cli/PartitionAddOnedriveTests.cs`, `PartitionAddDropboxTests.cs`, `PartitionReauthTests.cs`). Only the redirect URI's exact match against a real Entra/Dropbox registration is unverified (see the "not yet run against a real tenant/app" notes in both provider docs). |
| Provider docs (`onedrive.md`, `dropbox.md`, `README.md`) | **Done.** `docs/providers/onedrive.md` and `docs/providers/dropbox.md` were written in Tasks 6 and 9; `docs/providers/README.md` (this task) adds the cross-provider matrix and the manual runbook and links all four provider docs plus `localfs.md`/`s3.md`. |
| M9 carry-ins closed | **Done.** All four items Task 1 was dispatched against are implemented and reviewed clean (commit range `bb2c162..9ddd922`, review clean): the presigned `X-Amz-Signature` no longer reaches the access log, `/s/{token}` answers a uniform `404 share not found` on every dead end, the whole M9 whole-branch-review carry list (`ShareRepository.UpdateAsync`, the cursor split, the lockout sweep, etc.), and `CapturingLogSink.Shared`'s cross-class line loss. See `docs/IMPLEMENTATION_PLAN.md` M10's evidence paragraph for the full list. |
| Gate | **Green.** `dotnet build -warnaserror` clean; `dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf` green (see `task-10-report.md` for the exact count run at this task's commit). |

## Rulings made while writing this plan (the executor's ledger records execution rulings)

- **Ruling: both adapters are hand-written over `HttpClient`; no `Microsoft.Graph`, no `Dropbox.Api`.** DS §7.4 leaves it to the agent; each adapter is about a dozen endpoints, needs forward-only bodies whose retry policy it controls, and the SDKs would each add a dependency tree for calls we already know how to make. Cost if wrong: two adapters' worth of request-building code we own instead of a vendor's.
- **Ruling: OneDrive declares `RequiresUploadLength`, and an upload of unknown length is filtered out of placement rather than failed.** Graph's fragment `Content-Range` must carry the total on every request, so an S3 multipart upload (which never declares one, FS §5.5) cannot go to a OneDrive partition. Failing it would make a mixed fleet fail depending on which partition placement happened to pick; filtering makes the behaviour deterministic and the `507` explain itself. ADR-0023. Cost if wrong: one capability flag, one placement filter, and OneDrive partitions never receive S3-multipart uploads (they still receive every sized upload, including `psps cp`'s).
- **Ruling: the OneDrive adapter resolves its drive once, in `CreateAsync`, and its provider-hash capability follows `driveType`** (`business`/`documentLibrary` → `quickxor`, `personal` → `sha256`), unless the config already names both `driveId` and `driveType`, in which case no probe is made. A capability is a promise about every object on the partition, and which hash Graph fills depends on the drive: personal drives report `sha1Hash`/`sha256Hash`, business drives `quickXorHash` (DS §7.6 named only QuickXor — this plan widens it). Cost if wrong: one extra Graph call per adapter build (cached by partition id + `updated_at`), and a drive that cannot be read fails adapter construction rather than the first operation.
- **Ruling: `ObjectInfo.Path` carries the PROVIDER's spelling on a case-insensitive adapter.** The DS §7.5 sibling guard is a case comparison, and it can only be made against what the provider actually stored. DS §5 gains the sentence; the contract suite gains the fact. Cost if wrong: two adapters must map a name they already have in the response.
- **Ruling: the case-insensitive guard is one `StatAsync` in `UploadPreparer.PrepareOneAsync`, on the FINAL provider path, before the folder is created.** DS §7.5 asks for exactly this ("checked via `StatAsync` before put"); doing it in the preparer means one implementation serves the single-shot, resumable and S3 surfaces. Cost if wrong: one extra stat per upload to a case-insensitive partition.
- **Ruling: PKCE is carried as an opaque `OAuthStart.FlowState` that never leaves the server.** Neither OneDrive's public client nor Dropbox's scoped app issues a secret to a desktop application, and `OAuthClientResolver` already anticipated it. Making the field opaque keeps `IOAuthFlow` provider-neutral (Drive ignores it). ADR-0022. Cost if wrong: one nullable field on a record and one parameter on a method.
- **Ruling: `RefreshTokenSource` lives in `Psps.Core.Auth`, not twice in the adapters.** It is RFC 6749 §6 and nothing else — no provider SDK, no HTTP framework, just `HttpClient` and `System.Text.Json` — and both adapters need identical caching, single-flight refresh and 401 invalidation. The alternative (≈ 80 duplicated lines each) was rejected. Cost if wrong: a public Core type that only adapters use.
- **Ruling: a OneDrive fragment answered `200`/`201` with a driveItem is ADOPTED, and `CompleteAsync` returns it without a request.** Graph completes the upload when the declared total arrives, which happens whenever the object's size lands exactly on the 320 KiB grid and the tail is empty — the same far end of the ADR-0017 window Drive's probe-200 adoption handles. Cost if wrong: an upload whose size is an exact multiple of 320 KiB would report `409 UploadCorrupted`.
- **Ruling: Dropbox `RewindAsync` probes with a zero-byte `append_v2` and reads `correct_offset`.** Dropbox has no status endpoint for a session; the zero-byte append is the documented way to learn the committed offset, and the error carries it outright. Cost if wrong: one extra request per rewind.
- **Ruling: `ProviderRef` is the provider's id for both adapters** (`{"id":"…"}`), never a path: Dropbox and OneDrive ids survive moves, and every endpoint accepts them. Cost if wrong: nothing — a path ref would have broken on the first move.
- **Ruling: `ChunkAligner` and `KeyedAsyncLock` move to `Psps.Core.Upload` as public types.** OneDrive's 320 KiB grid is Drive's 256 KiB grid with a different constant; the alternative is a second copy of the one piece of code in the repo that is provably hard to get right. Cost if wrong: two public types in Core that only adapters instantiate.
- **Ruling: `Retry-After` is honoured by both new pipelines through a Polly `DelayGenerator` reading a value the error mapper stashed in `Exception.Data`.** DS §5.3 requires it for Dropbox and Graph documents it for every throttled response; the jittered ladder stays as the fallback. Cost if wrong: one delay generator per pipeline, and a provider that lies about `Retry-After` slows one call rather than the partition.
- **Ruling: neither adapter persists `PutOptions.UserMeta`** (the Drive ruling, for the same reason: the index is the truth and neither provider offers loss-free key/value storage on a file). `ContentType` is not stored either — Graph and Dropbox both derive it from the name on download, and ps-ps serves its own from the index. Cost if wrong: a rescan-rebuilt object loses metadata the index already holds.
- **Ruling: the live suites and the mixed-deployment runbook may close as recorded gaps**, exactly as M7's did, when no live accounts exist in the executing environment. Cost if wrong: M10's headline evidence is produced after the commit.
