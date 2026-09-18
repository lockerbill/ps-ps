# M9 — Share links

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development. One fresh implementer per task, TDD inside each task, gate `dotnet build -warnaserror && dotnet test -- --filter-not-trait Category=Conformance --filter-not-trait Category=Perf` before every commit. Steps use checkbox syntax. Implementers stage only their own paths by name and run `git status` before committing.

**Goal:** A file can be handed to someone without an API key: `POST /v1/shares` mints a link, `GET /s/{token}` streams the file anonymously with the same download semantics as `/v1/files/content` (Range, conditionals, `Content-Disposition: attachment`), optionally behind a password, capped by downloads and time, revocable, following the node through renames and refusing it while trashed; the public route is rate-limited per IP and per token with a lockout on repeated wrong passwords. FS §20 scenario 10 passes as an integration test, the limiter answers 429 after the configured burst, and a share on a trashed file is 404 until the file is restored.

**Architecture:** DS §8.5 (token = 32 random bytes base64url, only its SHA-256 stored; Argon2id password; the download counter is one conditional `UPDATE … WHERE downloads < max_downloads`), §9.4 (per-IP and per-token limits through `Microsoft.AspNetCore.RateLimiting`; 10 wrong passwords lock a token for 15 min; `nosniff`, `Content-Security-Policy: sandbox`, `Content-Disposition: attachment` on every share response), §10.1–10.2 (the share route is a minimal-API group mapped before the S3 catch-all; `s` is a reserved volume name), §3.2 (`shares` table, `sh_` ids), §10.3 (streaming); FS §6.3 (download headers, reused verbatim), §10 (the share contract), §13 (`/v1/shares` is `rw`; `/s/{token}` is `none`), §15 (`Unauthorized`, `NotFound`, `RateLimited`), §17 (`psps share create|list|revoke`), §18 (`server.publicUrl`, `share.rateLimitPerMinute`), §20.10. `ShareService` lives in Core behind an `IPasswordHasher` interface; the Argon2id implementation and the rate limiter live in `Psps.Server`, so Core stays free of ASP.NET and of the hashing package. A share row points at a **node id**: a rename keeps the link, a trash makes it dangling (404), a restore (which keeps the node id, `TrashService.RestoreAsync`) brings it back.

**Tech Stack:** `Konscious.Security.Cryptography.Argon2` 1.3.1 (already pinned in `Directory.Packages.props`, referenced by `Psps.Server` only); `Microsoft.AspNetCore.RateLimiting` (shared framework, no package); EF Core migration via the pinned local `dotnet-ef`. Tests: xunit.v3, FluentAssertions 7, `ServiceTestHarness` + `InMemoryIndex` for Core, `PspsFactory` (LocalFs) for integration, `CliRunner` for the CLI.

**Spec:** FS §6.3, §7, §10, §13, §15, §17, §18, §20.10; DS §3.2, §8.5, §9.4, §10.1–10.3, §14; `docs/IMPLEMENTATION_PLAN.md` M9; the M8 plan's "Deferred minors carried forward" (`docs/superpowers/plans/2026-09-16-m8-migration-integrity-index.md`).

## Global Constraints

- Same as M1–M8: `Psps.Core` references no SDK, no EF Core, no ASP.NET, and no hashing package (Argon2id is behind `IPasswordHasher`); never buffer a user file in memory or on disk (the share route streams exactly like `/v1/files/content`: `Response.ContentLength` set before the first write, `CopyToAsync` with the request's token); files stay as-is at `<root>/<virtual path>`; warnings as errors; nullable; all I/O async with `CancellationToken` last; no `TODO` without an issue reference.
- **Deletes.** M9 adds no provider delete. Revoking or expiring a share touches the `shares` row only.
- **Secrets.** The share token is stored only as its SHA-256 (hex) and is returned exactly once, in the `POST /v1/shares` response; it never appears in a log line, a list response, a job or an error message (the `/s/{token}` route logs the share **id**, never the token). Passwords are stored only as an Argon2id PHC string and are never logged or echoed; `LogRedaction` already masks properties named like `*token*`/`*secret*`/`*password*` — keep property names that way.
- **Public route hardening (DS §9.4).** Every `/s/{token}` response — 200, 206, 304, 401, 404, 416, 429 — carries `X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox`; every body-bearing success carries `Content-Disposition: attachment; filename="<ascii>"; filename*=UTF-8''<encoded>`. Expired, revoked, exhausted, dangling and unknown tokens are all `404 NotFound` with the same message (`share not found`) — no distinguishing detail (FS §10).
- **Download counting.** A download is counted when a `GET` is about to stream a body (200 or 206) — after the password and conditional checks, before the first byte — by the one atomic conditional update; `HEAD` and `304` never count; a `GET` whose counter update affects no row (exhausted by a concurrent download) is a `404`.
- Commit messages `M9.<step>: <what>` with the session trailers.

## Carried into M9 (from the M8 close-out; Task 5 owns them)

- **First item (parked by the M8 final review):** `PartitionService.AddAsync` enqueues its initial rescan directly, outside the drain↔rescan exclusion — Task 5 makes `AddAsync` skip the initial rescan with a Warning while a drain is queued/running (FS §4.4 sentence), so a partition added mid-drain cannot be both a drain target and under rescan.
- The remaining M8 deferred minors (the plan's "Deferred minors carried forward" list: governor clock step, migrator tests, drain `LastBlobId` test, scrub progress on resume, snapshot catch scope, rescan staleness predicate duplication, applied-plan retention keyed on `finished_at`, the `JobsApiTests` progress race, …) carry to M10 unless a Task 5 implementer finds one under 20 lines while in the file; any it fixes is named in its report.
- The Drive live gap (`PSPS_LIVE_GDRIVE_CONFIG`) stays an operator action.

## Existing code the tasks build on (read these, do not re-derive)

- Download: `src/Psps.Server/Api/Rest/FilesEndpoints.cs` `ContentAsync` (lines ~77–175: stat → `IsNotModified` → `RangeHeader.TryParse` → 416 → `SetContentHeaders` → HEAD → `download.OpenAsync` → `CopyToAsync`, `TruncatedContentException` → `http.Abort()`), the private helpers `IsNotModified`, `TruncateToSeconds`, `FormatHttpDate`, `SetContentHeaders(HttpResponse, NodeInfo, size, isPartial, start, end, length)`, `CopyBufferSize`; `src/Psps.Server/Api/Rest/RangeHeader.cs` (`TryParse(StringValues, out long? start, out long? end, out long? suffixLength)`); `src/Psps.Core/Services/DownloadService.cs` (`OpenAsync(VirtualPath, ByteRange?, ct)` → `DownloadResult(NodeInfo Node, Stream Content, long Start, long Length, long TotalSize, bool IsPartial)`; resolves node → blob → partition (`PartitionUnavailableException` for Disabled/Unreachable) → `RangeNotSatisfiableException` with `Details["size"]` → `adapters.GetAsync` → `OpenReadAsync` → `LengthCheckedReadStream`); `ServiceRecords.cs` `NodeInfo(Node Node, Blob? Blob, Partition? Partition)`.
- Auth/HTTP: `src/Psps.Server/Hosting/ScopePolicies.cs` (`ReadOnly = "ro"`, `ReadWrite = "rw"`, `Admin = "admin"`); `.AllowAnonymous()` on `HealthEndpoints`; `Hosting/PspsExceptionHandler.cs` `Map` (add `RateLimitedException → 429`; `UnauthorizedException → 401`, `NotFoundException → 404` exist); `Hosting/PayloadTooLargeEnvelopeMiddleware.cs` (writes the FS §15 envelope outside the exception handler — the limiter's `OnRejected` writes the same way); `Hosting/EmptyJsonBodyMiddleware.cs`; `PspsServer.cs` `ConfigurePipeline` (order: RequestId → Serilog → PayloadTooLarge → InsecureTransport → ExceptionHandler → ForwardedHeaders (when `Server:TrustedProxies` non-empty) → EmptyJsonBody → `UseRouting` → `UseAuthentication` → `UseAuthorization` → `Map*Endpoints` → `MapS3Endpoints` last); `WithJsonBodySizeLimit()`; `src/Psps.Core/Paths/PathRules.cs` `ReservedVolumeNames` already contains `"s"`.
- Errors: `src/Psps.Core/Errors/{PspsException,NamespaceErrors,AuthErrors}.cs` — `PspsException(code, message)` with `Details`; `ValidationException`, `NotFoundException`, `UnauthorizedException`, `ForbiddenException`.
- Settings: `src/Psps.Core/Options/PspsOptions.cs` (`ShareOptions.RateLimitPerMinute = 60` exists; `ServerOptions.PublicUrl` (nullable) and `TrustedProxies`), `IPspsSettings.Share`, `SettingsCatalog` (`share.rateLimitPerMinute` `Integer(…, 1, 10_000)` exists), `FakePspsSettings` (`Current` mutable).
- Ids/clock/security: `src/Psps.Core/Ids/Id.cs` (`Id.Share = "sh"`, `Id.New(prefix)`), `Time/IClock.cs`, `Security/ApiKeyFormat.cs` (`Create()` → `(Token, Prefix, Hash)`, `HashOf(token)` = SHA-256 hex — the token pattern to copy), `Security/*` for where `ShareToken` goes.
- Index: `src/Psps.Index/PspsDbContext.cs` (add `DbSet<Share> Shares`), `Configurations/ApiKeyConfiguration.cs` + `Conversions.cs` (the configuration pattern: snake_case columns, `DateTimeOffsetToUnixMs`, `NullableDateTimeOffsetToUnixMs`), `Repositories/ApiKeyRepository.cs` (the small-repository pattern; `SaveChangesMappingUniqueViolationAsync`), `Repositories/JobRepository.cs` (`ExecuteUpdateAsync` conditional-write pattern from M8), `Migrations/` (latest `20260916023749_M8Migration`; new one via `dotnet ef migrations add M9Shares --project src/Psps.Index --startup-project src/Psps.Index`), `IndexServiceCollectionExtensions.cs` (repository registration).
- Nodes/trash: `INodeRepository.GetByIdAsync(id)` (live or trashed), `Node.{State,Kind,BlobId,Path,Name,ContentType,Mtime}`, `NodeState { Live, Trashed, Missing }`, `TrashService.RestoreAsync(RestoreRequest)` keeps the node id (`MarkLiveAsync(node, …)`), `NamespaceService.StatAsync`, `MoveAsync`.
- Client/CLI: `src/Psps.Client/PspsClient.cs` (`SendJsonAsync<T>(HttpMethod, uri, body, ct)`; `RestoreAsync`/`PurgeTrashEntryAsync` as POST/DELETE patterns; `PspsApiException(status, code, message, details, requestId)`), `Models.cs` (`<Thing>Model` records, `PageModel<T>(Items, NextCursor)`), `src/Psps.Cli/Commands/TrashCommands.cs` (`Build(CliContext)` group pattern; `--older-than` ISO-8601 duration parsing; `CliUsageException`), `Output.cs` (`WriteJson`, `FormatMtime`), `ExitCodes.cs` (`Ok 0, Generic 1, Usage 2, NotFound 3, Conflict 4, …, Auth 6`; `From(PspsApiException)`), `Program.cs` (`root.Subcommands.Add(XCommands.Build(ctx))`).
- Tests: `tests/Psps.Core.Tests/Services/ServiceTestHarness.cs` (constructs every Core service over `InMemoryIndex Index`, `FakeClock Clock`, `FakePspsSettings Settings`; add `Shares`), `Fakes/InMemoryIndex*.cs` (one partial per milestone — add `InMemoryIndex.M9.cs`), `tests/Psps.Index.Tests/*RepositoryTests.cs` + `SqliteFixture`, `tests/Psps.Server.Tests/PspsFactory.cs` (`CreateAsync(o => …)`, `CreateClient(token)` — `token: ""` sends no `Authorization`; `CreateKeyAsync(ApiScope)`; `AdminToken`; `ExtraConfig["Share:RateLimitPerMinute"]`; `PartitionDir(name)`), `Support/*`, `Acceptance/Scenario5TrashTests.cs` (trash/restore over HTTP), `Cli/CliRunner.cs` (`RunAsync(args)` → `CliRun(Exit, Out, Err)`), `Cli/TrashCommandsTests.cs` or `JobsCommandsTests.cs` (CLI test pattern).

## Shared contracts (defined once here; tasks reference them)

```csharp
// ─── Task 1: schema, domain, repository, token, password hashing ───────────────────────────────
// Psps.Core.Domain
public sealed class Share { string Id; string TokenHash; string NodeId; DateTimeOffset ExpiresAt; int? MaxDownloads; int Downloads; string? PasswordHash; DateTimeOffset CreatedAt; DateTimeOffset? RevokedAt; DateTimeOffset? LastAccessAt; }
public enum ShareState { Active, Expired, Revoked, Exhausted, Dangling }                                  // computed by ShareService.StateOf(share, node, now), never stored
// Psps.Core.Abstractions.Index
public interface IShareRepository
{
    Task AddAsync(Share share, CancellationToken ct);
    Task<Share?> GetByIdAsync(string id, CancellationToken ct);
    Task<Share?> GetByTokenHashAsync(string tokenHash, CancellationToken ct);
    Task<Page<Share>> ListAsync(string? cursor, int limit, CancellationToken ct);                         // newest first (Id DESC); cursor = base64url(last Id)
    Task UpdateAsync(Share share, CancellationToken ct);                                                  // revoke: RevokedAt only
    Task<bool> TryConsumeDownloadAsync(string id, DateTimeOffset now, CancellationToken ct);              // ONE statement: UPDATE shares SET downloads = downloads + 1, last_access_at = @now WHERE id = @id AND revoked_at IS NULL AND expires_at > @now AND (max_downloads IS NULL OR downloads < max_downloads) → rows == 1
}
// Psps.Core.Security
public interface IPasswordHasher { string Hash(string password); bool Verify(string password, string hash); }
public static class ShareToken
{
    public static (string Token, string Hash) Create();          // 32 random bytes → base64url without padding (43 chars); Hash = HashOf(Token)
    public static string HashOf(string token);                    // SHA-256 of the UTF-8 token, lower hex (as ApiKeyFormat.HashOf)
    public static bool LooksValid(string token);                  // 43 chars of [A-Za-z0-9_-]; cheap pre-check so a garbage path never costs a query
}
// Psps.Core.Errors
public sealed class RateLimitedException(string message, TimeSpan retryAfter) : PspsException("RateLimited", message) { TimeSpan RetryAfter { get; } }   // → 429 + Retry-After

// ─── Task 2: ShareService ───────────────────────────────────────────────────────────────────────
public sealed record CreateShareRequest(VirtualPath Path, DateTimeOffset ExpiresAt, int? MaxDownloads, string? Password);
public sealed record CreatedShare(Share Share, string Token);                                              // the URL is the HTTP layer's (needs publicUrl / the request host)
public sealed record ShareInfo(Share Share, Node? Node, ShareState State);                                 // Node null only when the row is gone (never, with the FK) — kept for a defensive list
public sealed record ShareAccess(Share Share, NodeInfo Info);                                              // a resolved public request: the live node, its blob and partition
public sealed class ShareService(IShareRepository shares, INodeRepository nodes, IBlobRepository blobs, IPartitionRepository partitions, IPasswordHasher hasher, ShareLockout lockout, IClock clock, ILogger<ShareService> log)
{
    public Task<CreatedShare> CreateAsync(CreateShareRequest request, CancellationToken ct);              // NotFound: no live file at Path; Validation: a folder ("only files can be shared"), ExpiresAt <= now, MaxDownloads < 1, Password empty-but-present
    public Task<Page<ShareInfo>> ListAsync(string? cursor, int limit, CancellationToken ct);
    public Task<ShareInfo> GetAsync(string id, CancellationToken ct);                                      // NotFound
    public Task<ShareInfo> RevokeAsync(string id, CancellationToken ct);                                   // idempotent: a second revoke returns the row unchanged
    public Task<ShareAccess> ResolveAsync(string token, string? password, CancellationToken ct);           // see the rules below
    public Task<bool> TryConsumeAsync(Share share, CancellationToken ct);                                  // shares.TryConsumeDownloadAsync(share.Id, now); mutates share.Downloads/LastAccessAt on success
    public static ShareState StateOf(Share share, Node? node, DateTimeOffset now);                          // Revoked > Expired > Exhausted > Dangling (node null, not Live, or not a file) > Active
}
// ResolveAsync rules, in this order: !ShareToken.LooksValid → NotFoundException("share not found"); no row for HashOf(token) → same; lockout.IsLocked(share.Id) → RateLimitedException("too many failed password attempts", remaining); StateOf != Active → NotFoundException("share not found") (revoked, expired, exhausted, dangling all read the same); PasswordHash != null: password null → UnauthorizedException("password required"), Verify false → lockout.RecordFailure(share.Id) then UnauthorizedException("password required"), Verify true → lockout.Reset(share.Id); load blob + partition as DownloadService does (BlobNotFound / PartitionUnavailable propagate) → ShareAccess.
public sealed class ShareLockout(IClock clock)                                                             // process-wide singleton; DS §9.4 "failed password attempts counted per token, lock 15 min after 10"
{
    public const int MaxFailures = 10; public static readonly TimeSpan Duration = TimeSpan.FromMinutes(15);
    public bool IsLocked(string shareId, out TimeSpan remaining);
    public void RecordFailure(string shareId);                                                             // the 10th failure sets lockedUntil = now + Duration and resets the counter
    public void Reset(string shareId);
}
// DownloadService gains: public Task<DownloadResult> OpenAsync(NodeInfo info, ByteRange? range, CancellationToken ct)   // the path overload stats and delegates; the share route calls this one with ShareAccess.Info

// ─── Task 3: HTTP ───────────────────────────────────────────────────────────────────────────────
// Psps.Server/Api/Rest/ContentStreaming.cs (internal static; extracted from FilesEndpoints, which now calls it)
internal static class ContentStreaming
{
    public static bool IsNotModified(HttpRequest request, string etag, DateTimeOffset lastModified);
    public static bool TryResolveRange(HttpRequest request, long size, out long start, out long end, out bool isPartial);   // false → caller answers 416 with Content-Range: bytes */size
    public static void SetContentHeaders(HttpResponse response, NodeInfo info, long size, bool isPartial, long start, long end, long length);
    public static Task CopyAsync(HttpContext http, DownloadResult result, ILogger log, string logName, CancellationToken ct);   // the CopyToAsync + TruncatedContentException → Abort block
    public static string FormatHttpDate(DateTimeOffset value);
}
// Psps.Server/Api/Rest/ShareEndpoints.cs — MapGroup("/v1/shares"), all ReadWrite:
//   POST /v1/shares {path, expiresIn?: ISO-8601 duration, expiresAt?: RFC 3339, maxDownloads?, password?} → 201 CreatedShareJson {id, url, expiresAt, path, maxDownloads, hasPassword}; exactly one of expiresIn/expiresAt else 400 Validation; url = ShareUrl.For(request, settings) + "/s/" + token
//   GET  /v1/shares?cursor=&limit= → {items: [ShareJson], nextCursor}; ShareJson {id, nodeId, path (null when dangling), state, expiresAt, maxDownloads, downloads, hasPassword, createdAt, revokedAt, lastAccessAt}
//   DELETE /v1/shares/{id} → 200 ShareJson (state "revoked"); unknown → 404
// Psps.Server/Api/Rest/SharePublicEndpoints.cs — MapMethods("/s/{token}", [GET, HEAD]).AllowAnonymous().WithMetadata(new ShareRouteMarker()); password from ?p= or Authorization: Bearer; 401 carries WWW-Authenticate: Bearer realm="psps-share"
// Psps.Server/Hosting/ShareUrl.cs — static string For(HttpRequest request, IPspsSettings settings): settings.Current.Server.PublicUrl trimmed of a trailing "/" when set, else "{scheme}://{host}" of the request (after forwarded headers) with one Warning per process
// Psps.Server/Hosting/ShareRateLimiting.cs — AddShareRateLimiting(IServiceCollection): options.GlobalLimiter = PartitionedRateLimiter.CreateChained(perIp, perToken); each partitioner returns RateLimitPartition.GetNoLimiter("-") unless http.GetEndpoint() carries ShareRouteMarker; perIp: FixedWindow(permitLimit = settings.Share.RateLimitPerMinute, window 1 min, queueLimit 0) keyed by RemoteIpAddress; perToken: FixedWindow(10, 1 min, 0) keyed by the token route value; RejectionStatusCode 429; OnRejected writes the FS §15 envelope {error:{code:"RateLimited", …, requestId}} + Retry-After (seconds, from the lease's RetryAfter metadata, else 60) + the two security headers. app.UseRateLimiter() sits between UseRouting and UseAuthentication.
// Psps.Server/Hosting/PspsExceptionHandler.cs — RateLimitedException → 429 with Retry-After: ceil(RetryAfter.TotalSeconds); the share route's exception responses also get the security headers (a small endpoint filter on the /s group adds them to every response, including error paths, before the handler writes).

// ─── Task 4: client + CLI ───────────────────────────────────────────────────────────────────────
// Psps.Client: CreateShareAsync(string path, TimeSpan? expiresIn, DateTimeOffset? expiresAt, int? maxDownloads, string? password, ct) → CreatedShareModel(Id, Url, ExpiresAt, Path, MaxDownloads, HasPassword)
//              ListSharesAsync(string? cursor, int? limit, ct) → PageModel<ShareModel>;  RevokeShareAsync(string id, ct) → ShareModel
//              ShareModel(Id, NodeId, Path?, State, ExpiresAt, MaxDownloads?, Downloads, HasPassword, CreatedAt, RevokedAt?, LastAccessAt?)
// Psps.Cli: psps share create ps:/path [--expires 7d|P7D] [--expires-at 2026-10-01T00:00:00Z] [--max-downloads n] [--password pw] · psps share list [--cursor] [--limit] · psps share revoke <id>
//   --expires accepts the shorthand 30s|45m|12h|7d and ISO-8601 (the TrashCommands parser); default 7d; --expires and --expires-at together → usage error (exit 2)
//   create prints the URL on its own line, then "expires <yyyy-MM-dd HH:mm> UTC" and, when set, "max downloads n" / "password protected"; --json prints CreatedShareModel
//   list prints a table: ID  STATE  PATH  DOWNLOADS  EXPIRES  CREATED (downloads as "n/max" or "n"); revoke prints "revoked <id>"
```

---

## Task 1: Schema, domain, repository, token and password hashing — `shares` table, `IShareRepository`, `ShareToken`, `IPasswordHasher` + Argon2id

**Files:**
- Create: `src/Psps.Core/Domain/Share.cs` (+ `ShareState` in `Enums.cs`), `src/Psps.Core/Abstractions/Index/IShareRepository.cs`, `src/Psps.Core/Security/ShareToken.cs`, `src/Psps.Core/Security/IPasswordHasher.cs`, `src/Psps.Core/Errors/ShareErrors.cs` (`RateLimitedException`), `src/Psps.Index/Configurations/ShareConfiguration.cs`, `src/Psps.Index/Repositories/ShareRepository.cs`, `src/Psps.Index/Migrations/<ts>_M9Shares.cs` (+ Designer, snapshot), `src/Psps.Server/Security/Argon2PasswordHasher.cs`, `tests/Psps.Core.Tests/Fakes/InMemoryIndex.M9.cs`, `tests/Psps.Core.Tests/Fakes/FakePasswordHasher.cs`
- Modify: `src/Psps.Index/PspsDbContext.cs` (`DbSet<Share>`), `src/Psps.Index/IndexServiceCollectionExtensions.cs` (register `IShareRepository`), `src/Psps.Server/Psps.Server.csproj` (`<PackageReference Include="Konscious.Security.Cryptography.Argon2" />`), `src/Psps.Server/PspsServer.cs` (`IPasswordHasher` → `Argon2PasswordHasher` singleton), `src/Psps.Server/Hosting/PspsExceptionHandler.cs` (`RateLimitedException → 429` + `Retry-After`), `docs/DESIGN_SPEC.md` §3.2 (`shares`: `node_id` FK **ON DELETE CASCADE** — a purged node takes its dangling shares with it; unique index on `token_hash`; index `(node_id)`), §8.5 (Argon2id parameters and the PHC string)
- Test: `tests/Psps.Index.Tests/ShareRepositoryTests.cs`; `tests/Psps.Core.Tests/Security/ShareTokenTests.cs`; `tests/Psps.Server.Tests/Security/Argon2PasswordHasherTests.cs`

**Interfaces:** Produces everything under "Task 1" in the shared contracts. Consumes nothing new.

- [ ] **Step 1: Failing `ShareRepositoryTests`** (SQLite fixture, a live file node seeded): add → `GetByIdAsync` round-trips all ten columns; `GetByTokenHashAsync` finds by hash and returns null for an unknown hash; adding a second row with the same `TokenHash` throws the unique-violation mapping (the same exception type `ApiKeyRepositoryTests` asserts for a duplicate prefix — read that test and assert the same); `ListAsync(null, 2)` returns newest first with a cursor, `ListAsync(cursor, 2)` continues strictly after it, and the last page has `NextCursor == null`; `UpdateAsync` persists `RevokedAt`; `TryConsumeDownloadAsync`: `MaxDownloads = 2` → true, true, false (`Downloads == 2`, `LastAccessAt == now` after the first true, unchanged by the false); `MaxDownloads = null` → true ten times; a revoked row → false; a row with `ExpiresAt <= now` → false; deleting the node row cascades to its shares (assert the share is gone after `DELETE FROM nodes`).
- [ ] **Step 2: Implement** `Share`, `ShareState`, `IShareRepository`, `ShareConfiguration` (table `shares`; `id` PK; `token_hash` unique index `ix_shares_token_hash`; `node_id` FK → `nodes` cascade, index `ix_shares_node_id`; `expires_at`, `created_at` unix-ms; `revoked_at`, `last_access_at` nullable unix-ms; `max_downloads` nullable int; `downloads` int default 0; `password_hash` nullable text), the migration `M9Shares`, `ShareRepository` (`AsNoTracking` reads; `TryConsumeDownloadAsync` as one `ExecuteUpdateAsync` returning `rows == 1`), `PspsDbContext.Shares`, DI registration, `InMemoryIndex.M9.cs` (a `Dictionary<string, Share>`; `TryConsumeDownloadAsync` applies the same predicate under the fake's lock).
- [ ] **Step 3: Failing `ShareTokenTests`**: `Create()` twice → different tokens, each 43 chars matching `^[A-Za-z0-9_-]{43}$`, no `=`; `HashOf(token)` is 64 lower-hex chars and equals `Convert.ToHexStringLower(SHA256.HashData(UTF8(token)))`; `Hash == HashOf(Token)`; `LooksValid` false for `""`, 42 chars, 44 chars, a `+` or `/` or `=` inside, and true for a created token. Failing `Argon2PasswordHasherTests` (Server tests project, real hasher): `Hash("correct horse")` starts with `$argon2id$v=19$m=65536,t=3,p=1$`, two hashes of the same password differ (fresh salt) and both `Verify` true; `Verify("wrong", hash)` false; `Verify` false (not throwing) for `""`, `"not-a-phc-string"`, a PHC string with a truncated hash, and `$argon2i$…` (wrong variant); a 1 KiB password hashes and verifies. Failing `RateLimitedException` mapping test in `tests/Psps.Server.Tests/HostingConfigurationTests.cs` (where the other `PspsExceptionHandler` mappings are asserted): throwing `RateLimitedException("x", 90 s)` from a test endpoint → 429, `Retry-After: 90`, envelope `code == "RateLimited"`.
- [ ] **Step 4: Implement** `ShareToken` (`RandomNumberGenerator.GetBytes(32)` → base64url via `Base64Url.EncodeToString` / `Convert.ToBase64String` with `+/` → `-_` and padding stripped, matching `ApiKeyFormat`'s secret encoding), `IPasswordHasher`, `FakePasswordHasher` (`Hash(p) = "fake$" + p`, `Verify` = ordinal compare — never used in Server), `Argon2PasswordHasher` (`Argon2id` with `Salt = 16 random bytes`, `DegreeOfParallelism = 1`, `Iterations = 3`, `MemorySize = 65536` KiB, 32-byte hash; PHC output `$argon2id$v=19$m=65536,t=3,p=1$<base64 salt no padding>$<base64 hash no padding>`; `Verify` parses the string, re-derives with the embedded parameters (so a future parameter change still verifies old hashes), compares with `CryptographicOperations.FixedTimeEquals`, and returns false on any parse failure), `RateLimitedException` + the handler mapping.
- [ ] **Step 5: Docs, gate, commit** `M9.1: shares table and repository, ShareToken, IPasswordHasher with Argon2id, RateLimited error`.

---

## Task 2: `ShareService`, `ShareLockout`, `DownloadService.OpenAsync(NodeInfo, …)`

**Files:**
- Create: `src/Psps.Core/Services/ShareService.cs`, `src/Psps.Core/Services/ShareRecords.cs` (`CreateShareRequest`, `CreatedShare`, `ShareInfo`, `ShareAccess`), `src/Psps.Core/Security/ShareLockout.cs`
- Modify: `src/Psps.Core/Services/DownloadService.cs` (the `NodeInfo` overload; the path overload becomes stat + delegate), `src/Psps.Server/PspsServer.cs` (scoped `ShareService`, singleton `ShareLockout`), `tests/Psps.Core.Tests/Services/ServiceTestHarness.cs` (`Shares`, `Lockout`, `PasswordHasher = new FakePasswordHasher()`), `docs/DESIGN_SPEC.md` §8.5 (the resolve order, the lockout store, the counting rule), `docs/FUNCTIONAL_SPEC.md` §10 (what counts as a download; `HEAD`/`304` do not; the 401/404/429 answers)
- Test: `tests/Psps.Core.Tests/Services/ShareServiceTests.cs`, `tests/Psps.Core.Tests/Security/ShareLockoutTests.cs`, `tests/Psps.Core.Tests/Services/DownloadServiceTests.cs` (extend: the `NodeInfo` overload)

**Interfaces:** Produces everything under "Task 2". Consumes Task 1 (`IShareRepository`, `ShareToken`, `IPasswordHasher`, `RateLimitedException`), `NamespaceService`/`INodeRepository`, `DownloadService`.

- [ ] **Step 1: Failing `ShareLockoutTests`** (FakeClock): nine `RecordFailure` → `IsLocked` false; the tenth → true with `remaining == 15 min`; `Advance(15 min)` → false and the counter restarted (ten more failures needed to lock again); `Reset` after five failures → the next five do not lock; two share ids are independent; `IsLocked` for an unknown id is false.
- [ ] **Step 2: Failing `ShareServiceTests`** (harness; one live file `/vol/a.txt` of 11 bytes, `Settings` default, `FakePasswordHasher`):
  - **create**: `CreateAsync(/vol/a.txt, now+7d, null, null)` → a row with `TokenHash == ShareToken.HashOf(result.Token)`, `NodeId == the node's id`, `Downloads == 0`, `PasswordHash == null`, `CreatedAt == now`; with a password → `PasswordHash == hasher.Hash(pw)` shape (the fake's `fake$` prefix) and never the plaintext; a folder → `ValidationException` ("only files can be shared"); an unknown path → `NotFoundException`; `ExpiresAt <= now` → `ValidationException`; `MaxDownloads = 0` → `ValidationException`; `Password = ""` → `ValidationException`;
  - **resolve**: the token → `ShareAccess` with `Info.Node.Id == nodeId`, `Info.Blob`/`Info.Partition` non-null; a token that fails `LooksValid` → `NotFoundException` with **no** repository call (assert via the fake's call count, or a token repository spy); an unknown but well-formed token → `NotFoundException`; revoked / expired (advance the clock) / exhausted (`MaxDownloads = 1` after one `TryConsumeAsync`) / dangling (trash the file through `TrashService`) → all `NotFoundException` with the identical message `share not found`; after `TrashService.RestoreAsync` the same token resolves again; after `NamespaceService.MoveAsync` to `/vol/b.txt` it resolves and `Info.Node.Path == "/vol/b.txt"`; a `Missing`-state node → `NotFoundException`;
  - **password**: with a password set, `ResolveAsync(token, null)` → `UnauthorizedException`; wrong password → `UnauthorizedException` and `lockout` records one failure; correct → `ShareAccess` and the failure counter is reset; ten wrong → the eleventh call (even with the right password) → `RateLimitedException` with `RetryAfter == 15 min`; a share without a password ignores a supplied one;
  - **consume**: `TryConsumeAsync` true then false for `MaxDownloads = 1`, and the in-memory `share.Downloads`/`LastAccessAt` updated on true; null max → always true;
  - **list/revoke/state**: `ListAsync(null, 10)` newest first with `State` computed (`Active`, then after `RevokeAsync` → `Revoked`; an expired one → `Expired`; exhausted → `Exhausted`; trashed → `Dangling`, `Node` still returned so the HTTP layer can show nothing but the id); `RevokeAsync` twice → same `RevokedAt`; `RevokeAsync` unknown → `NotFoundException`; `StateOf` precedence: a revoked-and-expired share is `Revoked`.
- [ ] **Step 3: Failing `DownloadServiceTests` addition**: `OpenAsync(info, range)` with a `NodeInfo` from `StatAsync` streams the same bytes and the same `DownloadResult` fields as the path overload; a `NodeInfo` whose node is trashed → `NotFoundException`.
- [ ] **Step 4: Implement** `ShareLockout` (a `ConcurrentDictionary<string, Entry>` of `(int Failures, DateTimeOffset? LockedUntil)`; entries older than the lock duration with zero failures are dropped opportunistically on `RecordFailure`), `ShareRecords`, `ShareService` exactly per the shared-contract rules (log at Information with the **share id** on create/revoke and at Warning on a lockout trip — never the token, never the password), the `DownloadService` overload, DI, harness wiring.
- [ ] **Step 5: Docs, gate, commit** `M9.2: ShareService with node-following resolve, password lockout and atomic download counting`.

---

## Task 3: HTTP — `/v1/shares`, public `/s/{token}`, shared content streaming, security headers, rate limiting

**Files:**
- Create: `src/Psps.Server/Api/Rest/ContentStreaming.cs`, `src/Psps.Server/Api/Rest/ShareEndpoints.cs`, `src/Psps.Server/Api/Rest/SharePublicEndpoints.cs` (+ `ShareRouteMarker`), `src/Psps.Server/Hosting/ShareUrl.cs`, `src/Psps.Server/Hosting/ShareRateLimiting.cs`, `src/Psps.Server/Hosting/ShareResponseHeadersFilter.cs` (an `IEndpointFilter` adding `X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox` via `OnStarting`, so error responses written later by the exception handler carry them too)
- Modify: `src/Psps.Server/Api/Rest/FilesEndpoints.cs` (call `ContentStreaming`; delete the private copies), `src/Psps.Server/Api/Rest/Dto.cs` (`ShareJson`, `CreatedShareJson`, `CreateShareRequestJson`, `SharePageJson`), `src/Psps.Server/PspsServer.cs` (`AddShareRateLimiting`, `UseRateLimiter()` after `UseRouting()`, `MapShareEndpoints()` + `MapSharePublicEndpoints()` before `MapS3Endpoints()`), `src/Psps.Server/Hosting/PspsExceptionHandler.cs` (`UnauthorizedException` on the share route adds `WWW-Authenticate: Bearer realm="psps-share"` — or the endpoint sets it before throwing; pick one and test it), `docs/FUNCTIONAL_SPEC.md` §10 (URL building, `?p=`/Bearer, list shape, 429 envelope), §13 (rows already exist; add `HEAD /s/{token}`), §15 (`RateLimited` now answered with `Retry-After`), §18 (`server.publicUrl`: when unset, share URLs use the requesting host and a Warning is logged), `docs/DESIGN_SPEC.md` §9.4 (as built: chained global limiter keyed off the route marker; lockout in memory), §10.1 (the share group and the public route)
- Test: `tests/Psps.Server.Tests/Api/ShareEndpointsTests.cs`, `tests/Psps.Server.Tests/Api/SharePublicEndpointTests.cs`, `tests/Psps.Server.Tests/Api/ShareRateLimitTests.cs`, `tests/Psps.Server.Tests/RangeAndConditionalTests.cs` and `FilesApiTests.cs` (the existing download tests must stay green after the extraction — run them, do not rewrite them)

**Interfaces:** Produces everything under "Task 3". Consumes Task 2 (`ShareService`, `ShareAccess`, `DownloadService.OpenAsync(NodeInfo, …)`), Task 1 (`RateLimitedException`), `ScopePolicies`, `PayloadTooLargeEnvelopeMiddleware`'s envelope writer (its envelope-writing code is private to `PayloadTooLargeEnvelopeMiddleware`; extract it into `Hosting/ErrorEnvelope.cs` — `static Task WriteAsync(HttpContext http, int status, string code, string message)` — and call it from both places).

- [ ] **Step 1: Extract `ContentStreaming`** from `FilesEndpoints` with no behaviour change; run `tests/Psps.Server.Tests` `RangeAndConditionalTests` and `FilesApiTests` and keep them green. Commit `M9.3a: ContentStreaming extracted from FilesEndpoints` (its own commit so the refactor diff is reviewable alone).
- [ ] **Step 2: Failing `ShareEndpointsTests`** (rw client): `POST /v1/shares {path, expiresIn: "P7D"}` → 201, `id` starts `sh_`, `url == "<publicUrl>/s/<43-char token>"` (factory sets `Server:PublicUrl = "https://files.example"`), `expiresAt` = now+7d (±1 min), `path`, `hasPassword false`; with `expiresAt` → that instant; both or neither → 400 `Validation`; `maxDownloads: 0` → 400; a folder → 400; unknown path → 404; ro key → 403; no key → 401; `GET /v1/shares` lists it newest first with `state: "active"`, `downloads 0`, `nodeId`; `?limit=1` pages with `nextCursor`; `DELETE /v1/shares/{id}` → 200 `state: "revoked"`, again → 200 unchanged; unknown → 404; the list never contains a `token`/`url` field (assert the JSON has no property whose name contains `token` or `url`); with `Server:PublicUrl` unset the `url` uses the request's scheme and host (`http://localhost`) and a Warning is logged (assert via the test log sink if one exists, else just the URL).
- [ ] **Step 3: Failing `SharePublicEndpointTests`** (anonymous client `CreateClient("")`; a 64 KiB file with a non-ASCII name `résumé (final).pdf` uploaded first): `GET /s/{token}` → 200, body byte-identical, `Content-Type` from the node, `Content-Length`, `ETag`, `Last-Modified`, `Accept-Ranges: bytes`, `X-Psps-Sha256`, `X-Psps-Partition`, `Content-Disposition` starts with `attachment;` and contains exactly `filename*=UTF-8''r%C3%A9sum%C3%A9%20%28final%29.pdf` (the ASCII `filename=` fallback is whatever `ContentDispositionHeaderValue.SetHttpFileName` emits; assert only that it is present), `X-Content-Type-Options: nosniff`, `Content-Security-Policy: sandbox`; `HEAD` → same headers, empty body, **not counted**; `Range: bytes=10-19` → 206 with `Content-Range: bytes 10-19/65536` and 10 bytes; `Range: bytes=70000-` → 416 with `Content-Range: bytes */65536` and the security headers; `If-None-Match: <etag>` → 304 with the security headers, not counted; `GET` on a share with `maxDownloads: 1` → 200 then 404 (scenario 10's core), and the 404 body is the FS §15 envelope with `code == "NotFound"` and message `share not found`; unknown token, 42-char token, revoked, expired (`PspsFactory` has no clock override: create with `expiresAt` two seconds out and `await Task.Delay(2500)` — one such fact only), trashed file (`DELETE /v1/files?path=`) → all 404 with the identical body; after `POST /v1/trash/{id}/restore` → 200 again; after `POST /v1/files/move` → 200 at the same URL; **password**: `GET` → 401 with `WWW-Authenticate: Bearer realm="psps-share"` and the security headers; `?p=wrong` → 401; `?p=right` → 200; `Authorization: Bearer right` → 200; ten `?p=wrong` → the eleventh `?p=right` → 429 `RateLimited` with `Retry-After` ≈ 900; the `/s/{token}` route needs **no** API key and a request **with** a valid API key behaves the same; a `GET /s/` (no token) is not a share route (S3 answers — assert it is not a 500).
- [ ] **Step 4: Failing `ShareRateLimitTests`**: factory with `ExtraConfig["Share:RateLimitPerMinute"] = "3"`; four anonymous `GET /s/{token}` from one client → 200 ×3 then 429 with `Retry-After` (1–60), the FS §15 envelope `code: "RateLimited"`, `X-Request-Id`, and the two security headers; `HEAD` counts against the limit too; a `GET /v1/files/content` with an API key from the same client is **not** limited (the marker keeps the limiter off REST); a second share token from the same IP shares the IP budget (the fourth request to either token is 429); per token: `RateLimitPerMinute = 100`, eleven requests to one token → the eleventh is 429 while a different token still answers 200.
- [ ] **Step 5: Implement** `ShareEndpoints` (validation of the body: `expiresIn` parsed with `XmlConvert.ToTimeSpan`, `expiresAt` with `DateTimeOffset.TryParse` round-trip; `ShareUrl.For`), `SharePublicEndpoints` (the flow in this exact order: `ShareResponseHeadersFilter` → `shares.ResolveAsync(token, password)` → `ContentStreaming.IsNotModified` → 304 → `TryResolveRange` → 416 → `SetContentHeaders` + `Content-Disposition` via `Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment").SetHttpFileName(node.Name)` → `HEAD` returns → `shares.TryConsumeAsync` false → `NotFoundException("share not found")` → `download.OpenAsync(access.Info, range)` → `ContentStreaming.CopyAsync`; the log line names `share.Id` only), `ShareUrl`, `ShareRateLimiting`, the pipeline changes, the DTOs, `WWW-Authenticate`, docs.
- [ ] **Step 6: Gate, commit** `M9.3: POST/GET/DELETE /v1/shares, public GET|HEAD /s/{token} with range, conditionals and attachment disposition, security headers, per-IP and per-token rate limiting`.

---

## Task 4: Client and CLI — `PspsClient` share methods, `psps share create|list|revoke`

**Files:**
- Create: `src/Psps.Cli/Commands/ShareCommands.cs`
- Modify: `src/Psps.Client/PspsClient.cs`, `src/Psps.Client/Models.cs`, `src/Psps.Cli/Program.cs`, `docs/FUNCTIONAL_SPEC.md` §17 (the `share` row: options and output lines), `CLAUDE.md` commands (one `psps share create` line)
- Test: `tests/Psps.Server.Tests/Cli/ShareCommandsTests.cs`

**Interfaces:** Produces everything under "Task 4". Consumes Task 3's JSON shapes.

- [ ] **Step 1: Failing `ShareCommandsTests`** (`CliRunner` over a factory with `Server:PublicUrl = "https://files.example"` and one uploaded file): `psps share create ps:/vol/a.txt` → exit 0, first stdout line is `https://files.example/s/<43 chars>`, second `expires <yyyy-MM-dd HH:mm> UTC` seven days out; `--expires 12h` → 12 h out; `--expires PT30M` → 30 min; `--expires-at 2030-01-01T00:00:00Z` → that instant; `--expires 1d --expires-at …` → exit 2 and a usage message; `--max-downloads 3 --password s3cret` → the extra lines `max downloads 3` and `password protected`, and the password never appears on stdout/stderr; `--json` → `CreatedShareModel` JSON with `url`; a folder → exit 1 with the server's message; an unknown path → exit 3; `psps share list` → a header row and one row with the id, `active`, `/vol/a.txt`, `0/3`, the expiry; `--json` → `PageModel<ShareModel>`; `psps share revoke <id>` → `revoked <id>`, then `list` shows `revoked`; `revoke` unknown → exit 3.
- [ ] **Step 2: Implement** `PspsClient.CreateShareAsync/ListSharesAsync/RevokeShareAsync`, the models, `ShareCommands.Build(ctx)` (the duration shorthand parser: `^(\d+)([smhd])$` → `TimeSpan`; otherwise `XmlConvert.ToTimeSpan`; a parse failure → `CliUsageException`), `Program.cs` registration, docs.
- [ ] **Step 3: Gate, commit** `M9.4: PspsClient share methods, psps share create|list|revoke`.

---

## Task 5: Scenario 10, the trashed-share acceptance, the M8 carry, docs, acceptance table

**Files:**
- Create: `tests/Psps.Server.Tests/Acceptance/Scenario10ShareTests.cs`
- Modify: `src/Psps.Core/Services/PartitionService.cs` (`AddAsync`: skip the initial rescan with a Warning while a `drain` is queued/running), `tests/Psps.Core.Tests/Jobs/RescanJobTests.cs` (which already covers `AddAsync`'s initial rescan), `docs/FUNCTIONAL_SPEC.md` §4.4 (one sentence), `docs/IMPLEMENTATION_PLAN.md` (M9 status Done + gap line), `docs/DESIGN_SPEC.md` §14 (the scenario-10 row if the table lists scenarios), this plan (Acceptance table, below)
- Test: as above

**Interfaces:** Consumes Tasks 1–4. Produces nothing new.

- [ ] **Step 1: Failing `Scenario10ShareTests`** (the FS §20.10 wording, end to end through the CLI and anonymous HTTP): upload `/docs/report.pdf` (200 KiB random bytes) with an rw key; `psps share create ps:/docs/report.pdf --max-downloads 1` → the URL; an anonymous `GET` of that URL → 200, bytes identical to what was uploaded, `Content-Disposition: attachment` with `filename*=UTF-8''report.pdf`; a second anonymous `GET` → 404 `NotFound`; `psps share list` shows `1/1` and `exhausted`. Second fact — the IP-M9 acceptance: `psps share create ps:/docs/report.pdf` (no cap) → 200; `DELETE /v1/files?path=/docs/report.pdf` → the URL answers 404; `psps trash restore <id>` → the URL answers 200 with the same bytes. Third fact: with `Share:RateLimitPerMinute = 2`, three anonymous `GET`s → 200, 200, 429 with `Retry-After` (the "429 after the configured burst" acceptance, at the scenario level).
- [ ] **Step 2: Failing `RescanJobTests` addition**: a `drain` job queued (any partition) → `AddAsync` over a non-empty root creates the partition, enqueues **no** `rescan`, and logs a Warning naming the partition id; with no drain → the rescan is enqueued as before.
- [ ] **Step 3: Implement** the `AddAsync` guard (reuse `JobService.FindActiveByKindAsync(JobKinds.Drain)` from M8.9), the FS §4.4 sentence, make the scenario pass (it should already, given Tasks 1–4 — fix what it finds).
- [ ] **Step 4: Docs + acceptance table** (below) with real test names and the gate numbers; IP M9 status. Gate. Commit `M9.5: scenario 10, trashed-share and 429 acceptance, initial rescan yields to an active drain, M9 docs and acceptance`.

---

## Acceptance (filled by Task 5)

| Criterion (IP M9 / FS §20) | Evidence |
|---|---|
| Scenario 10: `--max-downloads 1` → first anonymous download succeeds with correct bytes and `Content-Disposition`; second returns 404 | |
| Rate limiter returns 429 after the configured burst in an integration test | |
| A share on a trashed file returns 404 and works again after restore | |
| Share follows the node through a rename; password 401/lockout 429; `HEAD`/`304` do not count | |
| Gate | |

## Rulings made while writing this plan (the executor's ledger records execution rulings)

- **Ruling: `IPasswordHasher` is a Core interface; Argon2id (Konscious) is implemented in `Psps.Server`.** CLAUDE.md keeps Core free of SDKs; DS §8.5 names the algorithm, not the assembly — cost if wrong: one interface.
- **Ruling: Argon2id parameters are m=64 MiB, t=3, p=1, 16-byte salt, 32-byte hash, stored as a PHC string; `Verify` re-derives from the embedded parameters.** OWASP's current recommendation; the PHC string lets the parameters change later without invalidating old hashes — cost if wrong: one constant set.
- **Ruling: the password-failure lockout is an in-memory per-process store (`ShareLockout`).** DS §9.4 says "counted per token"; the server is a single container (FS §1) — cost if wrong: a restart forgets a lockout.
- **Ruling: a download is counted when a `GET` is about to stream a 200/206 body; `HEAD` and `304` do not count; every `GET` counts even when it is a later `Range` of the same transfer.** FS §10 gives no finer rule; counting the start of each body is the only definition that cannot be gamed by ranges — cost if wrong: a browser's ranged download of a `--max-downloads 1` share can exhaust it (FS §10 sentence added).
- **Ruling: `POST /v1/shares` requires exactly one of `expiresIn`/`expiresAt`; the CLI defaults `--expires 7d`.** FS §10 lists expiry as the one non-optional field after `path`; FS §17 shows the CLI default — cost if wrong: one validation branch.
- **Ruling: when `server.publicUrl` is unset the share URL uses the request's scheme and host and the server logs one Warning.** FS §18 says "required" but a dev instance without it must still mint a usable link — cost if wrong: a link that names an internal host.
- **Ruling: the per-IP and per-token limits are one chained global `PartitionedRateLimiter` that returns a no-op partition for every endpoint without the `ShareRouteMarker`.** `RequireRateLimiting` policies are single-partition; the chained global limiter is the framework's way to combine two keys, and the marker keeps REST and S3 untouched — cost if wrong: one limiter registration.
- **Ruling: `shares.node_id` is `ON DELETE CASCADE`.** A purged node's shares were dangling already, and a share row must never be what refuses a purge — cost if wrong: one FK option.
- **Ruling: `/s/{token}` answers 401 with `WWW-Authenticate: Bearer realm="psps-share"` when a password is required or wrong; a locked token answers 429 `RateLimited` with `Retry-After` even when the password is right.** — cost if wrong: two headers.
- **Ruling: the `/v1/shares` list never returns a URL.** The token is stored only as a hash, so the URL exists exactly once, in the create response — cost if wrong: none (FS §10 already implies it).
- **Ruling: the M8 "initial rescan under a drain" carry is closed by skipping the initial rescan with a Warning, not by refusing the add.** Adding a partition must keep working during a drain; the operator runs `psps partition rescan` afterwards — cost if wrong: one Warning the operator must act on.

## Rulings made during execution (controller decisions, in the order they were made; each ends with what it costs if wrong)

## Deferred minors carried forward (triaged by the final review)

## Final review
