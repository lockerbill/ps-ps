using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Storage adapter over one Google Drive account (DS §7.3). Files are stored as-is under a folder
/// named after the partition root, mirroring the virtual tree (ADR-0002), so the account stays browsable in
/// Drive's own UI.
///
/// <para>Drive has no paths — every object is an opaque id with a list of parents — so the adapter keeps a
/// <see cref="FolderIdCache"/> and pays a <c>files.list</c> per unresolved folder level. It also allows two
/// files with the same name in one folder, which ps-ps' tree does not: wherever a name has to identify an
/// object, the OLDEST <c>createdTime</c> wins and the rest are left alone for a rescan to report as import
/// conflicts (FS §7 — rescan never deletes).</para>
///
/// <para>Nothing is ever buffered: uploads stream the caller's forward-only content straight into the
/// multipart POST (see <see cref="GoogleDriveBodyStream"/>), which is also why the client library's own
/// retries are off and the Polly pipeline only retries requests without a body (DS §5.3).</para></summary>
internal sealed partial class GoogleDriveAdapter : IStorageAdapter
{
    private const string Provider = GoogleDriveErrors.Provider;

    /// <summary>What <see cref="PutResult.ProviderHashKind"/> carries when Drive reported a hash
    /// (ADR-0016). Drive's <c>md5Checksum</c> is a plain MD5 of the stored bytes.</summary>
    private const string Md5Kind = "md5";

    private readonly GoogleDriveClient _client;
    private readonly GoogleDriveLimits _limits;
    private readonly GoogleDrivePipeline _pipeline;
    private readonly FolderIdCache _folders;
    private readonly ILogger _logger;

    public GoogleDriveAdapter(
        GoogleDriveClient client,
        string rootName,
        string? baseFolderId,
        GoogleDriveLimits limits,
        GoogleDriveResilienceOptions resilience,
        GoogleDriveRateLimiter limiter,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(rootName);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(resilience);
        ArgumentNullException.ThrowIfNull(limiter);
        ArgumentNullException.ThrowIfNull(logger);

        _client = client;
        _limits = limits;
        _logger = logger;
        _pipeline = new GoogleDrivePipeline(resilience, limiter);
        _folders = new FolderIdCache(
            client,
            _pipeline,
            string.IsNullOrEmpty(baseFolderId) ? GoogleDriveConfig.MyDriveFolderId : baseFolderId,
            rootName,
            logger);
    }

    /// <summary>Exactly what DS §7.3 says, and nothing inferred. No
    /// <see cref="AdapterCapabilities.CaseSensitive"/>: Drive matches names case-insensitively in its UI and
    /// allows duplicates outright, so Core must apply the same sibling check it applies to Dropbox.
    ///
    /// <para>No <see cref="AdapterCapabilities.ProviderSha256"/> either, even though Drive has returned a
    /// <c>sha256Checksum</c> since 2023. The flag is a promise about every object on the partition, and
    /// Drive only fills the field for content it has finished hashing — a file uploaded by another tool may
    /// have none. The value is still recorded per object when it is there
    /// (<see cref="ObjectInfo.Sha256"/>); the partition's <c>provider_hash_kind</c> stays <c>md5</c>, which
    /// Drive always has (ADR-0016).</para></summary>
    public AdapterCapabilities Capabilities =>
        AdapterCapabilities.ServerSideMove
        | AdapterCapabilities.ServerSideCopy
        | AdapterCapabilities.ReportsQuota
        | AdapterCapabilities.RangeRead
        | AdapterCapabilities.ProviderMd5
        | AdapterCapabilities.PreservesMtime;

    /// <summary>One <c>about.get</c> (DS §7.3): it proves the refresh token, the OAuth client and Drive's
    /// availability in a single cheap call, and brings the quota back with it. An outage is a report, not a
    /// failure — but a refused credential is thrown.
    ///
    /// <para>The distinction is <c>HealthService</c>'s, not this adapter's: a returned
    /// <c>HealthResult(Ok: false)</c> is counted towards the three-strikes breaker with
    /// <c>authFailure: false</c>, and only a THROWN <see cref="StorageAuthException"/> records
    /// <c>authFailure: true</c> and moves the partition to <c>unreachable</c> on the first failed sweep
    /// (FS §4.3, FS §20 scenario 11). A revoked grant is exactly that case — no number of further samples
    /// will fix it, and the user has to re-authorise — so it must propagate rather than be flattened into a
    /// report. Every other failure is a report: the account is fine and the provider may be back next
    /// sample.</para>
    ///
    /// <para>The probe runs with <c>retry: false</c>. A health check is a cadence-driven sample, not a
    /// request a user is waiting on: against a dead account the retry ladder's backoff dominates the whole
    /// check, which makes <c>partition add</c> crawl and pushes the check towards <c>HealthService</c>'s own
    /// timeout, while telling us nothing the next sample would not. The circuit breaker still observes the
    /// probe.</para></summary>
    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            var about = await _pipeline.ExecuteAsync(
                token =>
                {
                    var request = _client.Service.About.Get();
                    request.Fields = "storageQuota,user";
                    return request.ExecuteAsync(token);
                },
                retry: false,
                "check health",
                ct).ConfigureAwait(false);

            return new HealthResult(true, null, ToQuota(about));
        }
        catch (StorageAuthException)
        {
            throw;
        }
        catch (StorageException ex)
        {
            return new HealthResult(false, ex.Message, null);
        }
    }

    public async Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        var about = await _pipeline.ExecuteAsync(
            token =>
            {
                var request = _client.Service.About.Get();
                request.Fields = "storageQuota";
                return request.ExecuteAsync(token);
            },
            retry: true,
            "get quota",
            ct).ConfigureAwait(false);

        return ToQuota(about);
    }

    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            var rootId = await _folders.ResolveAsync(path, createMissing: false, ct).ConfigureAwait(false);
            return rootId is null
                ? null
                : new ObjectInfo(path, GoogleDriveRefs.ToRef(rootId), IsFolder: true, 0, null, null, null, null, null);
        }

        var parentId = await _folders.ResolveAsync(path.Parent, createMissing: false, ct).ConfigureAwait(false);
        if (parentId is null)
        {
            return null;
        }

        var file = await _folders.FindChildAsync(parentId, path.Name, ct).ConfigureAwait(false);
        // DS §5: report the provider's own spelling of the name (file.Name), not necessarily the one asked
        // for — Drive's name lookup may itself be case-insensitive, and the listing path below already builds
        // ObjectInfo.Path this way for exactly that reason.
        return file is null ? null : ToObjectInfo(path.Parent.Combine(file.Name), file);
    }

    /// <summary>A plain <c>GET files/{id}?alt=media</c> over the service's authenticated client: the
    /// generated download helper buffers into a stream the caller supplies, which is exactly what the
    /// no-buffering rule forbids for a file of arbitrary size.</summary>
    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        var fileId = GoogleDriveRefs.FromRef(@ref);

        var response = await _pipeline.ExecuteAsync(
            async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, _client.MediaUri(fileId));
                if (range is { } window)
                {
                    request.Headers.Range = new RangeHeaderValue(window.Start, window.End);
                }

                var message = await _client.Http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (!message.IsSuccessStatusCode)
                {
                    throw await FailureAsync(message, "open object", token).ConfigureAwait(false);
                }

                return message;
            },
            retry: true,
            "open object",
            ct).ConfigureAwait(false);

        // Opening the body happens after the pipeline has returned, so it is outside the pipeline's mapping
        // and needs its own: a connection that dies between the headers and the first byte would otherwise
        // leave a raw transport exception — and a response still holding that connection — escaping an
        // adapter that is only ever allowed to throw StorageException (DS §5.4).
        Stream body;
        try
        {
            body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            response.Dispose();
            throw GoogleDriveErrors.Map(ex, "open object");
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return new GoogleDriveResponseStream(response, body);
    }

    /// <summary>A single <c>uploadType=multipart</c> POST: one JSON metadata part and one media part that is
    /// the caller's stream, hashed as it goes past (DS §7.3).
    ///
    /// <para>It is written by hand rather than through <c>FilesResource.Create(file, stream, type)</c>,
    /// because that helper always speaks the RESUMABLE protocol — it would turn a 1 MiB put into a session
    /// handshake plus a chunk, and it insists on a seekable stream. Above
    /// <see cref="GoogleDriveLimits.MultipartMax"/> the resumable protocol IS the right answer, and the put
    /// hands over to <see cref="GoogleDriveUploadSession"/> (see <c>GoogleDriveAdapter.Upload.cs</c>).</para>
    ///
    /// <para><see cref="PutOptions.UserMeta"/> is deliberately not persisted (DS §7.3 ruling): Drive's
    /// <c>appProperties</c> cap a key and value at 124 bytes together and the whole map at 30 entries, so a
    /// round trip through Drive would silently truncate metadata the index already holds losslessly. The
    /// index is the truth for user metadata; <see cref="PutOptions.ContentType"/> and
    /// <see cref="PutOptions.Mtime"/> are stored, because Drive owns those.</para></summary>
    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        if (path.IsRoot)
        {
            throw new StorageException(Provider, "put object failed: the partition root is a folder.");
        }

        if (length > _limits.MultipartMax)
        {
            return await PutResumableAsync(path, content, length, options, ct).ConfigureAwait(false);
        }

        var parentId = await RequireFolderAsync(path.Parent, ct).ConfigureAwait(false);

        var md5 = new IncrementalMd5();
        var body = new GoogleDriveBodyStream(content, length, md5);

        using var request = new HttpRequestMessage(HttpMethod.Post, _client.UploadUri("multipart", GoogleDriveQueries.UploadFields))
        {
            Content = BuildMultipart(Metadata(path.Name, parentId, options), body, length, options.ContentType),
        };

        HttpResponseMessage response;
        try
        {
            response = await _pipeline.ExecuteAsync(
                async token =>
                {
                    var message = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (!message.IsSuccessStatusCode)
                    {
                        throw await FailureAsync(message, "put object", token).ConfigureAwait(false);
                    }

                    return message;
                },
                retry: false,
                "put object",
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "content");
        }

        // Reading the answer happens after the pipeline has returned, so it is outside the pipeline's mapping
        // and needs its own: a 2xx whose body is not Drive's JSON — a captive portal, a proxy error page —
        // would otherwise throw a raw Google/JSON exception out of an adapter that is only ever allowed to
        // throw StorageException (DS §5.4), and one quoting a body nothing had scrubbed.
        DriveFile created;
        using (response)
        {
            try
            {
                created = await _client.Service.DeserializeResponse<DriveFile>(response).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not StorageException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                throw GoogleDriveErrors.Map(ex, "put object");
            }
        }

        if (body.BytesRead != length)
        {
            throw new StorageException(Provider, $"content length mismatch: expected {GoogleDriveQueries.Format(length)} got {GoogleDriveQueries.Format(body.BytesRead)}.");
        }

        await body.DrainAsync("content", ct).ConfigureAwait(false);

        if (created?.Id is not { Length: > 0 } id)
        {
            throw new StorageException(Provider, "put object failed: the provider returned no id.");
        }

        var md5Hex = Convert.ToHexStringLower(md5.Finish());
        var providerHash = created.Md5Checksum is { Length: > 0 } remote ? remote : null;

        if (providerHash is not null && !string.Equals(providerHash, md5Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, "the object's md5Checksum does not match the uploaded content.");
        }

        return new PutResult(
            GoogleDriveRefs.ToRef(id),
            length,
            md5Hex,
            created.Sha256Checksum is { Length: > 0 } sha ? sha : null,
            providerHash,
            ETag: null,
            ProviderHashKind: providerHash is null ? null : Md5Kind);
    }

    /// <summary>Drive has no atomic rename-over: <c>files.update</c> happily leaves a second file with the
    /// same name in the folder, and the adapter's own "oldest wins" rule would then keep answering with the
    /// object that was supposed to be replaced. So the destination is cleared first and the update follows
    /// (DS §7.3 ruling). The window between the two is the price of the provider's model; a crash inside it
    /// leaves the destination missing rather than wrong, which is the failure Core can recover from.</summary>
    public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var fileId = GoogleDriveRefs.FromRef(@ref);
        var destinationParent = await RequireFolderAsync(to.Parent, ct).ConfigureAwait(false);
        var current = await GetFileAsync(fileId, "id,parents", "move object", ct).ConfigureAwait(false);

        await ClearDestinationAsync(destinationParent, to.Name, fileId, sourceMayOccupy: true, "move object", ct).ConfigureAwait(false);

        var oldParents = string.Join(
            ',',
            (current.Parents ?? []).Where(parent => !string.Equals(parent, destinationParent, StringComparison.Ordinal)));

        var updated = await _pipeline.ExecuteAsync(
            token =>
            {
                var request = _client.Service.Files.Update(new DriveFile { Name = to.Name }, fileId);
                request.AddParents = destinationParent;
                request.RemoveParents = oldParents.Length == 0 ? null : oldParents;
                request.Fields = "id,md5Checksum";
                request.SupportsAllDrives = true;
                return request.ExecuteAsync(token);
            },
            retry: true,
            "move object",
            ct).ConfigureAwait(false);

        // The moved object may itself be a folder, and anything the cache knew under its old or new path is
        // now guesswork.
        _folders.Invalidate(to);

        return ToTransferResult(updated, fileId);
    }

    public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var fileId = GoogleDriveRefs.FromRef(@ref);
        var destinationParent = await RequireFolderAsync(to.Parent, ct).ConfigureAwait(false);

        // Drive stamps a copy with the time it was made, so the source's modifiedTime has to be carried over
        // explicitly or the partition would quietly stop honouring PreservesMtime.
        var source = await GetFileAsync(fileId, "id,modifiedTime", "copy object", ct).ConfigureAwait(false);

        // A copy aimed at its own source's exact name in the same folder is refused inside, before any delete:
        // clearing the name would delete the very file being copied.
        await ClearDestinationAsync(destinationParent, to.Name, fileId, sourceMayOccupy: false, "copy object", ct).ConfigureAwait(false);

        var copied = await _pipeline.ExecuteAsync(
            token =>
            {
                var request = _client.Service.Files.Copy(
                    new DriveFile
                    {
                        Name = to.Name,
                        Parents = [destinationParent],
                        ModifiedTimeDateTimeOffset = source.ModifiedTimeDateTimeOffset,
                    },
                    fileId);
                request.Fields = "id,md5Checksum";
                request.SupportsAllDrives = true;
                return request.ExecuteAsync(token);
            },
            retry: true,
            "copy object",
            ct).ConfigureAwait(false);

        _folders.Invalidate(to);

        return ToTransferResult(copied, fileId);
    }

    /// <summary>Idempotent: a file that is already gone is a successful delete. Permanent, not Drive's
    /// trash — ps-ps keeps its own trash so the semantics are the same on every provider (DS §7.3).</summary>
    public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        var fileId = GoogleDriveRefs.FromRef(@ref);

        try
        {
            await _pipeline.ExecuteAsync(
                token =>
                {
                    var request = _client.Service.Files.Delete(fileId);
                    request.SupportsAllDrives = true;
                    return request.ExecuteAsync(token);
                },
                retry: true,
                "delete object",
                ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            // Already gone.
        }
    }

    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) =>
        await RequireFolderAsync(folder, ct).ConfigureAwait(false);

    /// <summary>Removes the folder when nothing lives in it. Never throws (DS §5.2): a folder that is not
    /// empty, or a provider hiccup, simply leaves it alone.</summary>
    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return; // the partition root outlives the objects in it.
        }

        try
        {
            var folderId = await _folders.ResolveAsync(folder, createMissing: false, ct).ConfigureAwait(false);
            if (folderId is null)
            {
                return;
            }

            var children = await _folders
                .ListAsync(GoogleDriveQueries.ChildrenOf(folderId), pageSize: 1, pageToken: null, "list folder", ct)
                .ConfigureAwait(false);

            if ((children.Files?.Count ?? 0) > 0)
            {
                return;
            }

            await _pipeline.ExecuteAsync(
                token =>
                {
                    var request = _client.Service.Files.Delete(folderId);
                    request.SupportsAllDrives = true;
                    return request.ExecuteAsync(token);
                },
                retry: true,
                "delete folder",
                ct).ConfigureAwait(false);

            _folders.Invalidate(folder);
        }
        catch (StorageException ex)
        {
            // Best effort, per the contract: an empty-folder cleanup never fails a caller's operation.
            _logger.LogDebug(ex, "Leaving the Drive folder {ProviderPath} in place.", folder.Value);
        }
    }

    /// <summary>Gives back everything this adapter built: the Drive client AND the Polly pipeline, whose
    /// concurrency limiter is this partition's alone (carried from the M7 close-out — the pipeline used to be
    /// built per adapter and never released). The SHARED token bucket is not touched: it belongs to
    /// <see cref="GoogleDriveRateLimiters"/> and to every other partition on the same OAuth client.</summary>
    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _pipeline.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static QuotaInfo ToQuota(Google.Apis.Drive.v3.Data.About? about) =>
        new(about?.StorageQuota?.Limit, about?.StorageQuota?.Usage);

    /// <summary>The metadata part of a multipart upload and of nothing else: Drive wants the name, where it
    /// goes, what it is and when it was last modified, and ps-ps has nothing else to tell it (see the
    /// user-metadata ruling on <see cref="PutAsync"/>).</summary>
    internal static JsonObject Metadata(string name, string parentId, PutOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var metadata = new JsonObject
        {
            ["name"] = name,
            ["parents"] = new JsonArray(parentId),
            ["mimeType"] = string.IsNullOrEmpty(options.ContentType) ? GoogleDriveLimits.DefaultFileMime : options.ContentType,
        };

        if (options.Mtime is { } mtime)
        {
            metadata["modifiedTime"] = Rfc3339(mtime);
        }

        return metadata;
    }

    /// <summary>Drive only accepts RFC 3339 in UTC; a local offset is rejected outright.</summary>
    internal static string Rfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static MultipartContent BuildMultipart(JsonObject metadata, Stream body, long length, string? contentType)
    {
        var multipart = new MultipartContent("related");

        var json = new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json");
        multipart.Add(json);

        var media = new StreamContent(body);
        media.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrEmpty(contentType) ? GoogleDriveLimits.DefaultFileMime : contentType);

        // Declared out of band: the body is not seekable, so nothing downstream could measure it, and
        // without a length the whole multipart body would go out chunked.
        media.Headers.ContentLength = length;
        multipart.Add(media);

        return multipart;
    }

    private static ObjectInfo ToObjectInfo(ProviderPath path, DriveFile file)
    {
        var isFolder = string.Equals(file.MimeType, GoogleDriveLimits.FolderMime, StringComparison.Ordinal);
        var providerHash = file.Md5Checksum is { Length: > 0 } md5 ? md5 : null;

        return new ObjectInfo(
            path,
            GoogleDriveRefs.ToRef(file.Id),
            isFolder,
            isFolder ? 0 : GoogleDriveQueries.SizeOf(file.Size),
            file.ModifiedTimeDateTimeOffset,
            providerHash,
            file.Sha256Checksum is { Length: > 0 } sha ? sha : null,
            providerHash,
            ETag: null,
            ProviderHashKind: providerHash is null ? null : Md5Kind);
    }

    /// <summary>A transfer reports the destination's own hash, which fell out of the transfer's response —
    /// never an extra <c>files.get</c> (ADR-0016).</summary>
    private static TransferResult ToTransferResult(DriveFile? result, string fallbackId)
    {
        var id = result?.Id is { Length: > 0 } value ? value : fallbackId;
        var hash = result?.Md5Checksum is { Length: > 0 } md5 ? md5 : null;

        return new TransferResult(GoogleDriveRefs.ToRef(id), hash, hash is null ? null : Md5Kind);
    }

    private static async Task<StorageException> FailureAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        try
        {
            return await GoogleDriveErrors.FromResponseAsync(response, operation, ct).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task<string> RequireFolderAsync(ProviderPath folder, CancellationToken ct) =>
        await _folders.ResolveAsync(folder, createMissing: true, ct).ConfigureAwait(false)
        ?? throw new StorageException(Provider, $"create folder failed: '{folder.Value}' could not be resolved.");

    private async Task<DriveFile> GetFileAsync(string fileId, string fields, string operation, CancellationToken ct) =>
        await _pipeline.ExecuteAsync(
            token =>
            {
                var request = _client.Service.Files.Get(fileId);
                request.Fields = fields;
                request.SupportsAllDrives = true;
                return request.ExecuteAsync(token);
            },
            retry: true,
            operation,
            ct).ConfigureAwait(false);

    /// <summary>Makes room at a destination name. Every same-named FILE goes, not just the oldest: the point
    /// of the call is that after it, the name identifies exactly one object — the one about to be put there.
    ///
    /// <para>A same-named FOLDER is never cleared, and the transfer is refused instead. ADR-0021 authorises
    /// deleting the objects already carrying the destination name — a name collision — and on Drive
    /// <c>files.delete</c> of a folder permanently deletes the folder AND its entire subtree, which is an
    /// unbounded amount of content the caller's "overwrite this name" never asked about. Refusing is the only
    /// answer that cannot destroy data: Core's own sibling rules mean a live folder and a live file never
    /// share a path, so reaching this is a provider-side conflict a rescan has to reconcile.</para>
    ///
    /// <para>Only an occupant carrying EXACTLY the destination name is ever cleared. Drive's by-name lookup
    /// may match regardless of case, and a file called <c>Report.txt</c> is a different object in ps-ps' tree
    /// from <c>report.txt</c> — one the caller never asked to replace — so such an occupant refuses the
    /// transfer as a conflict. On a move (<paramref name="sourceMayOccupy"/>) the object being moved
    /// (<paramref name="sourceFileId"/>) is skipped before that check, so a case-only rename of a file is
    /// Drive's plain rename and deletes nothing. A copy has no exception: its own source spelled differently
    /// only by case refuses the copy, and so does its own source under EXACTLY the destination name — a copy
    /// onto itself, where clearing the name would delete the file being copied. Both refusals are a
    /// <see cref="StorageConflictException"/>.</para>
    ///
    /// <para>The whole listing is judged before the first delete goes out, so a refused destination costs no
    /// deletes at all — not even of the files beside the folder.</para></summary>
    private async Task ClearDestinationAsync(string parentId, string name, string sourceFileId, bool sourceMayOccupy, string operation, CancellationToken ct)
    {
        var occupants = await _folders
            .ListAsync(GoogleDriveQueries.ChildNamed(parentId, name), pageSize: _limits.PageSize, pageToken: null, "list destination", ct)
            .ConfigureAwait(false);

        var clearable = new List<string>();
        foreach (var occupant in occupants.Files ?? [])
        {
            if (occupant.Id is not { Length: > 0 } id)
            {
                continue;
            }

            var isSource = string.Equals(id, sourceFileId, StringComparison.Ordinal);
            if (isSource && sourceMayOccupy)
            {
                continue;
            }

            if (!string.Equals(Nfc.Of(occupant.Name ?? string.Empty), name, StringComparison.Ordinal))
            {
                throw new StorageConflictException(
                    Provider,
                    $"{operation} failed: the destination name differs from an existing object's only by case, and the provider treats the two as one name; nothing was replaced.");
            }

            if (isSource)
            {
                throw new StorageConflictException(Provider, $"{operation} failed: the destination is the source itself; nothing was replaced.");
            }

            if (string.Equals(occupant.MimeType, GoogleDriveLimits.FolderMime, StringComparison.Ordinal))
            {
                // Never the name and never the path: this message travels out to the API surface, and the
                // conflict is fully described without it.
                throw new StorageException(
                    Provider,
                    $"{operation} failed: a folder already occupies the destination name, and a folder is never cleared (ADR-0021).");
            }

            clearable.Add(id);
        }

        foreach (var id in clearable)
        {
            await DeleteAsync(GoogleDriveRefs.ToRef(id), ct).ConfigureAwait(false);
        }
    }
}
