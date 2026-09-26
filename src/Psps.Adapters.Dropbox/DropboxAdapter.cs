using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Uploads;

namespace Psps.Adapters.Dropbox;

/// <summary>Storage adapter over one Dropbox account (DS §7.5). Files are stored as-is under a folder named
/// after the partition root, mirroring the virtual tree (ADR-0002), so the account stays browsable in
/// Dropbox's own UI.
///
/// <para>Like OneDrive's there is NO folder-id cache: every endpoint takes a path or an <c>id:</c> string, a
/// <see cref="ProviderRef"/> holds the id (it survives a move), and everything path-shaped is addressed by
/// path. The only thing remembered is which folders the adapter has already created, so a burst of uploads
/// into one new folder does not issue a create apiece.</para>
///
/// <para>Nothing is ever buffered: an upload streams the caller's forward-only content straight into the
/// request through <see cref="DropboxBodyStream"/>, hashed with Dropbox's own <c>content_hash</c> as it
/// goes, which is also why only requests without the caller's body are ever retried (DS §5.3).</para>
///
/// <para><b>Retried POSTs.</b> Every Dropbox call is a POST, so "retried" never means "safe by verb". Each
/// retried call below says in a comment why a second attempt after a lost answer cannot do harm.</para></summary>
internal sealed partial class DropboxAdapter : IStorageAdapter
{
    private const string Provider = DropboxErrors.Provider;

    private readonly DropboxClient _client;
    private readonly DropboxLimits _limits;
    private readonly DropboxPipeline _pipeline;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly int _maxErrorBodyBytes;
    private readonly string _root;

    /// <summary>Dropbox API paths of the folders this adapter has already created (or found), and a lock per
    /// path so the first of sixteen racing uploads is the only one that asks. Dropbox serialises the race
    /// itself; this saves requests, not correctness.</summary>
    private readonly ConcurrentDictionary<string, bool> _knownFolders = new(StringComparer.Ordinal);
    private readonly KeyedAsyncLock _folderLock = new();

    public DropboxAdapter(
        DropboxClient client,
        string rootName,
        DropboxLimits limits,
        DropboxResilienceOptions resilience,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(rootName);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(resilience);
        ArgumentNullException.ThrowIfNull(logger);

        _client = client;
        _root = rootName;
        _limits = limits;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _maxErrorBodyBytes = resilience.EffectiveMaxErrorBodyBytes;
        _pipeline = new DropboxPipeline(resilience, timeProvider);
    }

    /// <summary>Exactly what DS §7.5 says, and nothing inferred.
    ///
    /// <para>No <see cref="AdapterCapabilities.CaseSensitive"/>: Dropbox matches names case-insensitively,
    /// so Core's case-only-sibling guard applies, and every <see cref="ObjectInfo"/> this adapter builds
    /// reports the PROVIDER's spelling of the leaf name (DS §5). No
    /// <see cref="AdapterCapabilities.RequiresUploadLength"/>: an upload session needs no declared total, so
    /// an S3 multipart upload can land here. No <see cref="AdapterCapabilities.UnorderedParts"/>: appends are
    /// strictly sequential.</para></summary>
    public AdapterCapabilities Capabilities =>
        AdapterCapabilities.ServerSideMove
        | AdapterCapabilities.ServerSideCopy
        | AdapterCapabilities.ReportsQuota
        | AdapterCapabilities.RangeRead
        | AdapterCapabilities.ProviderDropboxHash
        | AdapterCapabilities.PreservesMtime;

    /// <summary>One <c>users/get_space_usage</c>: it proves the refresh token, the app and Dropbox's
    /// availability in one cheap call, and brings the quota back with it. <b>No retry</b> — a health check is
    /// a cadence-driven sample, not a request a user waits on (the same rule as Drive and OneDrive, DS §7.4).
    /// A refused credential is THROWN, because only a thrown <see cref="StorageAuthException"/> flips the
    /// partition to <c>unreachable</c> on the first failed sweep (FS §4.3); every other failure is a
    /// report.</summary>
    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            var quota = await ReadSpaceUsageAsync("check health", retry: false, ct).ConfigureAwait(false);
            return new HealthResult(true, null, quota);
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

    /// <summary>The same call as <see cref="CheckHealthAsync"/>, but WITH retry: a quota read is on the
    /// <c>partition add</c> path and in placement, where a caller is waiting (DS §7.4's ruling, which applies
    /// here unchanged).</summary>
    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => ReadSpaceUsageAsync("get quota", retry: true, ct);

    /// <summary><c>files/get_metadata</c> by path. DS §5: the returned path carries the PROVIDER's own
    /// spelling of the leaf — <c>report.txt</c> asked, <c>Report.txt</c> stored, <c>Report.txt</c>
    /// reported — NFC-normalised; the ancestors keep the caller's spelling, which is all the sibling guard
    /// compares (the DS §7.4 ruling). A missing object, or a tombstone, is null.</summary>
    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        var entry = await StatEntryAsync(path, "stat object", ct).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        return ToObjectInfo(path.IsRoot ? ProviderPath.Root : path.Parent.Combine(Nfc.Of(entry.Name)), entry);
    }

    /// <summary><c>files/download</c> on the content host, the id in <c>Dropbox-API-Arg</c> and the caller's
    /// window as a <c>Range</c> header. The response is released when the returned stream is disposed.</summary>
    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        var fileId = DropboxRefs.FromRef(@ref);
        var argument = new JsonObject { ["path"] = fileId };

        // Retried: a download changes nothing, so a second attempt after a lost answer is harmless.
        var response = await _pipeline.ExecuteAsync(
            async token =>
            {
                var sent = await _client.SendAsync(
                    () => Ranged(DropboxClient.ContentRequest("files/download", argument), range),
                    replayable: true,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                try
                {
                    if (!sent.IsSuccessStatusCode)
                    {
                        using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);
                        throw await DropboxErrors.FromResponseAsync(sent, "open object", _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                    }

                    // A server may ignore Range and answer 200 with the whole object; handing that to a caller
                    // who asked for a window would serve the wrong bytes as if they were right.
                    if (range is { } window && !(window.Start == 0 && window.End is null) && sent.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new StorageException(Provider, "open object failed: the provider ignored the requested range.");
                    }

                    return sent;
                }
                catch
                {
                    sent.Dispose();
                    throw;
                }
            },
            retry: true,
            "open object",
            ct).ConfigureAwait(false);

        // Opening the body happens after the pipeline has returned, so it needs its own mapping: a
        // connection dying between the headers and the first byte must not escape as a raw exception.
        Stream body;
        try
        {
            body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            response.Dispose();
            throw DropboxErrors.Map(ex, "open object");
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return new DropboxResponseStream(body, response);
    }

    /// <summary>One <c>files/upload</c> carrying the caller's stream, hashed with Dropbox's
    /// <c>content_hash</c> in flight and checked against the one the response reports (DS §7.5, §7.6).
    ///
    /// <para><c>mode: overwrite</c> is the atomic replace the contract wants; <c>autorename: false</c> so a
    /// collision is never silently written somewhere else; <c>mute</c> so the user's devices are not
    /// notified about every blob; <c>strict_conflict: false</c> so an overwrite of an identical file is a
    /// success. <see cref="PutOptions.Mtime"/> becomes <c>client_modified</c> (whole seconds, UTC — Dropbox
    /// refuses fractions), which is what <see cref="AdapterCapabilities.PreservesMtime"/> promises.
    /// <see cref="PutOptions.UserMeta"/> and <see cref="PutOptions.ContentType"/> are not stored: the index
    /// holds both losslessly, and Dropbox derives a type from the name on download (the M10 ruling).</para>
    ///
    /// <para>Above <see cref="DropboxLimits.SingleShotMax"/> Dropbox wants an upload session, driven by
    /// <see cref="PutResumableAsync"/> (<c>DropboxAdapter.Upload.cs</c>).</para></summary>
    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        if (path.IsRoot)
        {
            throw new StorageException(Provider, "put object failed: the partition root is a folder.");
        }

        if (length > _limits.SingleShotMax)
        {
            return await PutResumableAsync(path, content, length, options, ct).ConfigureAwait(false);
        }

        var argument = CommitInfo(Api(path), options.Mtime);
        var hasher = new DropboxContentHash();
        var body = new DropboxBodyStream(content, length, hasher);

        DropboxEntry entry;
        try
        {
            // NOT retried, and never replayed on a 401: the request carries the caller's forward-only stream.
            entry = await _pipeline.ExecuteAsync(
                async token =>
                {
                    using var response = await _client.SendAsync(
                        () => DropboxClient.UploadRequest("files/upload", argument, body, length),
                        replayable: false,
                        HttpCompletionOption.ResponseHeadersRead,
                        token).ConfigureAwait(false);

                    using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);

                    if (!response.IsSuccessStatusCode)
                    {
                        throw await DropboxErrors.FromResponseAsync(response, "put object", _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                    }

                    return DropboxJson.ReadMetadata(
                        await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false),
                        "put object");
                },
                retry: false,
                "put object",
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw body.Translate(ex, "content");
        }

        if (body.BytesRead != length)
        {
            throw new StorageException(
                Provider,
                $"content length mismatch: expected {Format(length)} got {Format(body.BytesRead)}.");
        }

        await body.DrainAsync("content", ct).ConfigureAwait(false);

        return Verified(entry, length, hasher.FinishHex(), "put object");
    }

    /// <summary><c>files/move_v2</c> by id. Dropbox never overwrites on a move, so an occupied destination
    /// comes back <c>to/conflict/file</c> and is cleared under ADR-0021 (see <see cref="TransferAsync"/>).
    /// The result carries the moved object's own <c>content_hash</c>: it falls out of the move's response,
    /// costs no request, and is the same value the caller already held.</summary>
    public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
        TransferAsync("files/move_v2", DropboxRefs.FromRef(@ref), to, isMove: true, "move object", ct);

    /// <summary><c>files/copy_v2</c> by id, destination cleared the same way. Dropbox stamps the copy's
    /// <c>client_modified</c> from the source, so nothing extra is needed for
    /// <see cref="AdapterCapabilities.PreservesMtime"/>.</summary>
    public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
        TransferAsync("files/copy_v2", DropboxRefs.FromRef(@ref), to, isMove: false, "copy object", ct);

    /// <summary><c>files/delete_v2</c> by id. Idempotent: an id that no longer resolves is a successful
    /// delete. Dropbox keeps the file in its own deleted-files history — documented, never relied on; ps-ps
    /// keeps its own trash so the semantics are the same on every provider (FS §7).</summary>
    public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) =>
        DeleteByIdAsync(DropboxRefs.FromRef(@ref), "delete object", ct);

    /// <summary><c>mkdir -p</c>: <c>files/create_folder_v2</c> per level from the partition root down, and a
    /// <c>path/conflict/folder</c> is SUCCESS — somebody got there first. A <c>path/conflict/file</c> is
    /// not: a file sits where the folder must go, and that surfaces.
    ///
    /// <para>A <c>path/conflict/folder</c> is success only when the existing folder is spelled EXACTLY as asked
    /// (ADR-0025). Dropbox matches names case-insensitively, so the conflict for <c>Docs</c> may mean a folder
    /// called <c>docs</c>, a different folder in ps-ps' tree; accepting it would silently merge the two. For a
    /// level below the partition root the existing folder is therefore statted and its own name compared with
    /// the requested segment ordinally (both NFC): a case-only match is a
    /// <see cref="StorageConflictException"/>, and nothing below it is created. The partition root's own
    /// segments are the operator's configuration, not a ps-ps name, and are not judged.</para></summary>
    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        var levels = Levels(folder).ToList();
        var firstFolderLevel = levels.Count - folder.Segments.Length;

        for (var index = 0; index < levels.Count; index++)
        {
            var level = levels[index];
            if (_knownFolders.ContainsKey(level))
            {
                continue;
            }

            using (await _folderLock.AcquireAsync(level, ct).ConfigureAwait(false))
            {
                if (!_knownFolders.ContainsKey(level))
                {
                    var created = await CreateFolderAsync(level, ct).ConfigureAwait(false);
                    if (!created && index >= firstFolderLevel)
                    {
                        await EnsureExactSpellingAsync(
                            ProviderPath.Parse(string.Join('/', folder.Segments.Take(index - firstFolderLevel + 1))), ct).ConfigureAwait(false);
                    }

                    _knownFolders[level] = true;
                }
            }
        }
    }

    /// <summary>ADR-0025: the folder Dropbox says already holds <paramref name="folder"/>'s name must carry
    /// exactly that name. A refusal names neither the path nor a token: it travels out to the API
    /// surface.</summary>
    private async Task EnsureExactSpellingAsync(ProviderPath folder, CancellationToken ct)
    {
        var existing = await StatEntryAsync(folder, "create folder", ct).ConfigureAwait(false);
        if (existing is not null && !string.Equals(Nfc.Of(existing.Name), folder.Name, StringComparison.Ordinal))
        {
            throw new StorageConflictException(
                Provider,
                "create folder failed: the folder name differs from an existing object's only by case, and the provider treats the two as one name.");
        }
    }

    /// <summary>Removes the folder when nothing lives in it. Never throws (DS §5.2).</summary>
    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return; // the partition root outlives the objects in it.
        }

        try
        {
            var api = Api(folder);

            // Retried: a listing changes nothing.
            var page = await RpcAsync(
                "files/list_folder",
                new JsonObject { ["path"] = api, ["recursive"] = false, ["limit"] = 1 },
                retry: true,
                "list folder",
                DropboxJson.ReadListPage,
                ct).ConfigureAwait(false);

            // An empty page that still says has_more is not proof of an empty folder.
            if (page.Entries.Count > 0 || page.HasMore)
            {
                return;
            }

            // Retried: a second delete of a folder that is already gone answers not_found, which is fine.
            await RpcAsync(
                "files/delete_v2",
                new JsonObject { ["path"] = api },
                retry: true,
                "delete folder",
                static (_, _) => true,
                ct).ConfigureAwait(false);

            ForgetFolder(folder);
        }
        catch (StorageException ex)
        {
            // Best effort, per the contract: an empty-folder cleanup never fails a caller's operation.
            _logger.LogDebug(ex, "Leaving the Dropbox folder {ProviderPath} in place.", folder.Value);
        }
    }

    /// <summary>Gives back everything this adapter built: the client (and with it the access token it was
    /// holding) and the pipeline, whose concurrency limiter is this partition's alone.</summary>
    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _pipeline.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- request plumbing ---------------------------------------------------

    /// <summary>One authenticated RPC call through the pipeline. The body is parsed INSIDE the pipeline
    /// lambda, so a response that cannot be read is mapped exactly like any other failure and no raw
    /// exception can reach Core. RPC calls are always replayable on a 401: the JSON body is rebuilt for the
    /// second attempt.</summary>
    private async Task<T> RpcAsync<T>(
        string endpoint,
        JsonObject? argument,
        bool retry,
        string operation,
        Func<string, string, T> read,
        CancellationToken ct) =>
        await _pipeline.ExecuteAsync(
            async token =>
            {
                using var response = await _client.SendAsync(
                    () => DropboxClient.RpcRequest(endpoint, argument),
                    replayable: true,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                using var readGate = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);

                if (!response.IsSuccessStatusCode)
                {
                    throw await DropboxErrors.FromResponseAsync(response, operation, _client.Time, _maxErrorBodyBytes, readGate.Token).ConfigureAwait(false);
                }

                return read(await response.Content.ReadAsStringAsync(readGate.Token).ConfigureAwait(false), operation);
            },
            retry,
            operation,
            ct).ConfigureAwait(false);

    private Task<QuotaInfo> ReadSpaceUsageAsync(string operation, bool retry, CancellationToken ct) =>
        // Retried when asked: a read changes nothing.
        RpcAsync("users/get_space_usage", argument: null, retry, operation, DropboxJson.ReadSpaceUsage, ct);

    private async Task<DropboxEntry?> StatEntryAsync(ProviderPath path, string operation, CancellationToken ct)
    {
        var api = Api(path);

        try
        {
            // Retried: a read changes nothing.
            var entry = await RpcAsync(
                "files/get_metadata",
                new JsonObject { ["path"] = api },
                retry: true,
                operation,
                DropboxJson.ReadMetadata,
                ct).ConfigureAwait(false);

            return entry.Kind == DropboxEntryKind.Deleted ? null : entry;
        }
        catch (StorageNotFoundException)
        {
            return null;
        }
    }

    private async Task DeleteByIdAsync(string fileId, string operation, CancellationToken ct)
    {
        try
        {
            // Retried: a second delete after a lost answer finds the id gone, which is success below.
            await RpcAsync(
                "files/delete_v2",
                new JsonObject { ["path"] = fileId },
                retry: true,
                operation,
                static (_, _) => true,
                ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            // Already gone.
        }
    }

    /// <summary>A move or a copy, with ADR-0021's destination clearing.
    ///
    /// <para>Dropbox answers an occupied destination with <c>to/conflict/file</c> or
    /// <c>to/conflict/folder</c>. A FILE carrying exactly the destination name is content the caller asked
    /// to replace: it is statted, deleted BY ID (so a folder that appeared at the name in the meantime can
    /// never be what goes), and the transfer is tried exactly once more. Dropbox matches names
    /// case-insensitively, so the stat can also find a file whose name differs only by case — a different
    /// object in ps-ps' tree, which is refused as a conflict and never deleted. A FOLDER is never cleared —
    /// deleting it would take its whole subtree — so the transfer is refused and nothing is deleted. Any
    /// other conflict (<c>file_ancestor</c>) surfaces unchanged.</para>
    ///
    /// <para><b>The retry trap.</b> The call is retried by the pipeline, and a move whose success was lost in
    /// transit is then retried onto its own destination — where Dropbox finds the name occupied by the very
    /// object that was just moved there. Clearing that "occupant" would delete the caller's file. The
    /// occupant's id says whether it is ours: for a move it means the move already happened and it is
    /// reported as done; for a copy it means the copy was aimed at its own source, which is refused rather
    /// than deleting the source. A copy retried after a lost success finds its OWN earlier copy (a different
    /// id) and clears it like any other occupant — wasteful, never wrong.</para></summary>
    private async Task<TransferResult> TransferAsync(
        string endpoint,
        string sourceId,
        ProviderPath to,
        bool isMove,
        string operation,
        CancellationToken ct)
    {
        var argument = new JsonObject
        {
            ["from_path"] = sourceId,
            ["to_path"] = Api(to),
            ["autorename"] = false,
        };

        // At most two attempts: the first, and one more after a file occupant has been cleared. BOTH run
        // through the occupant-id guard, because both are pipeline-retried and either can lose its answer.
        for (var cleared = false; ; cleared = true)
        {
            StorageConflictException conflict;
            try
            {
                // Retried — safe only because of the occupant-id guard below (see the summary).
                var entry = await RpcAsync(endpoint, argument, retry: true, operation, DropboxJson.ReadWrapped, ct).ConfigureAwait(false);
                ForgetFolder(to);
                return Transferred(entry);
            }
            catch (StorageConflictException ex) when (DropboxErrors.HasSummary(ex, "to/conflict/folder"))
            {
                throw FolderRefusal(operation);
            }
            catch (StorageConflictException ex) when (DropboxErrors.HasSummary(ex, "to/conflict/file"))
            {
                conflict = ex;
            }

            if (await ResolveFileConflictAsync(sourceId, to, isMove, cleared, conflict, operation, ct).ConfigureAwait(false) is { } done)
            {
                ForgetFolder(to);
                return Transferred(done);
            }
        }
    }

    /// <summary>What to do about a <c>to/conflict/file</c>. Returns the occupant when it IS the moved object
    /// (the move already happened — a lost answer, retried); returns null once a foreign file occupant has
    /// been cleared and the transfer should be tried again; throws in every other case — nothing at the
    /// name any more (the provider's conflict surfaces), a folder (ADR-0021), an occupant spelled
    /// differently only by case (the source itself included), a copy onto its own source, or a second
    /// foreign occupant after one has already been cleared (the name is never cleared twice).</summary>
    private async Task<DropboxEntry?> ResolveFileConflictAsync(
        string sourceId,
        ProviderPath to,
        bool isMove,
        bool alreadyCleared,
        StorageConflictException conflict,
        string operation,
        CancellationToken ct)
    {
        var occupant = await StatEntryAsync(to, operation, ct).ConfigureAwait(false);
        if (occupant is null)
        {
            ExceptionDispatchInfo.Capture(conflict).Throw(); // nothing holds the name; the conflict is the provider's.
        }

        if (occupant.IsFolder)
        {
            throw FolderRefusal(operation);
        }

        // Dropbox resolved the path case-insensitively. An occupant spelled differently is a DIFFERENT name
        // in ps-ps' tree, which the caller never asked to replace — refused, nothing deleted. That holds when
        // the occupant is the source itself as well: a case-only rename Dropbox refused has not happened.
        if (!string.Equals(Nfc.Of(occupant.Name), to.Name, StringComparison.Ordinal))
        {
            throw new StorageConflictException(
                Provider,
                $"{operation} failed: the destination name differs from an existing object's only by case, and the provider treats the two as one name; nothing was replaced.");
        }

        if (string.Equals(occupant.Id, sourceId, StringComparison.Ordinal))
        {
            return isMove
                ? occupant
                : throw new StorageException(Provider, $"{operation} failed: the destination is the source itself.");
        }

        if (alreadyCleared)
        {
            ExceptionDispatchInfo.Capture(conflict).Throw();
        }

        await DeleteByIdAsync(occupant.Id!, operation, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Creates one folder level; true when it was created, false when Dropbox answered
    /// <c>path/conflict/folder</c> (a folder already holds the name — see <see cref="EnsureFolderAsync"/> for
    /// what is then checked).</summary>
    private async Task<bool> CreateFolderAsync(string apiPath, CancellationToken ct)
    {
        try
        {
            // Retried: a second create after a lost answer finds the folder there — path/conflict/folder,
            // which is success below.
            await RpcAsync(
                "files/create_folder_v2",
                new JsonObject { ["path"] = apiPath, ["autorename"] = false },
                retry: true,
                "create folder",
                static (_, _) => true,
                ct).ConfigureAwait(false);
            return true;
        }
        catch (StorageConflictException ex) when (DropboxErrors.HasSummary(ex, "path/conflict/folder"))
        {
            // Somebody created it first, which is exactly what mkdir -p wants. Narrowed to THIS summary: a
            // path/conflict/file means a file is in the way, and that is not a folder being there.
            return false;
        }
    }

    // ---- shaping ------------------------------------------------------------

    /// <summary>The Dropbox path of a partition path (throws, naming the rule, for a name Dropbox would
    /// refuse).</summary>
    internal string Api(ProviderPath path) => DropboxPaths.ToApiPath(_root, path);

    /// <summary>Every folder level from the account root down to <paramref name="folder"/>, as Dropbox API
    /// paths — the partition root walked segment by segment, because it may itself be nested.</summary>
    private IEnumerable<string> Levels(ProviderPath folder)
    {
        var full = Api(folder);
        var current = "";

        foreach (var segment in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = $"{current}/{segment}";
            yield return current;
        }
    }

    /// <summary>Drops a path and everything under it from the folder memo. Forgetting too much costs a
    /// create that answers <c>path/conflict/folder</c>; remembering a folder that is gone costs nothing
    /// either — Dropbox's upload creates missing parents itself — but it is kept honest all the same.</summary>
    private void ForgetFolder(ProviderPath folder)
    {
        string full;
        try
        {
            full = Api(folder);
        }
        catch (StorageException)
        {
            return;
        }

        var prefix = full + "/";
        _knownFolders.TryRemove(full, out _);

        foreach (var key in _knownFolders.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _knownFolders.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The upload arguments shared by <c>files/upload</c> and an upload session's
    /// <c>commit</c>.</summary>
    internal static JsonObject CommitInfo(string apiPath, DateTimeOffset? mtime)
    {
        var argument = new JsonObject
        {
            ["path"] = apiPath,
            ["mode"] = "overwrite",
            ["autorename"] = false,
            ["mute"] = true,
            ["strict_conflict"] = false,
        };

        if (mtime is { } stamp)
        {
            argument["client_modified"] = Timestamp(stamp);
        }

        return argument;
    }

    /// <summary>Checks what Dropbox says it stored against what went up, and builds the result. A size or
    /// hash disagreement means the object on the provider is not the caller's bytes, and it is refused
    /// rather than recorded as a good blob (Core discards the temporary it was written to).
    ///
    /// <para><paramref name="computedHash"/> is null for an upload session Core drives across requests: no
    /// in-flight hash can survive a restart, so the size is checked, the content hash must still be present
    /// (it is what scrub compares later), and Core verifies its own SHA-256 of the bytes.</para></summary>
    internal static PutResult Verified(DropboxEntry entry, long length, string? computedHash, string operation)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Kind != DropboxEntryKind.File)
        {
            throw new StorageException(Provider, $"{operation} failed: the provider did not report a file.");
        }

        if (entry.Size != length)
        {
            throw new StorageException(
                Provider,
                $"{operation} failed: the object's size ({Format(entry.Size)}) does not match the uploaded content ({Format(length)}).");
        }

        // Dropbox reports a content_hash for every file. An answer without one cannot be checked, and an
        // unchecked upload must not be recorded as a good blob.
        if (entry.ContentHash is not { } reported)
        {
            throw new StorageException(Provider, $"{operation} failed: the provider reported no content hash, so the upload cannot be verified.");
        }

        if (computedHash is not null && !string.Equals(reported, computedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, $"{operation} failed: the object's content hash does not match the uploaded content.");
        }

        return new PutResult(
            DropboxRefs.ToRef(entry.Id!),
            length,
            Md5: null,
            Sha256: null,
            reported,
            entry.Rev,
            ProviderHashKinds.Dropbox);
    }

    internal static ObjectInfo ToObjectInfo(ProviderPath path, DropboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var hash = entry.IsFolder ? null : entry.ContentHash;
        return new ObjectInfo(
            path,
            DropboxRefs.ToRef(entry.Id!),
            entry.IsFolder,
            entry.Size,
            entry.ClientModified ?? entry.ServerModified,
            Md5: null,
            Sha256: null,
            hash,
            entry.IsFolder ? null : entry.Rev,
            hash is null ? null : ProviderHashKinds.Dropbox);
    }

    private static TransferResult Transferred(DropboxEntry entry) =>
        entry.IsFolder || entry.ContentHash is null
            ? new TransferResult(DropboxRefs.ToRef(entry.Id!))
            : new TransferResult(DropboxRefs.ToRef(entry.Id!), entry.ContentHash, ProviderHashKinds.Dropbox);

    /// <summary>ADR-0021's folder exemption. Names neither the path nor a token: it travels out to the API
    /// surface, and the refusal is fully described without them.</summary>
    private static StorageException FolderRefusal(string operation) =>
        new(Provider, $"{operation} failed: a folder already occupies the destination name, and a folder is never cleared (ADR-0021).");

    private static HttpRequestMessage Ranged(HttpRequestMessage request, ByteRange? range)
    {
        if (range is { } window)
        {
            request.Headers.Range = new RangeHeaderValue(window.Start, window.End);
        }

        return request;
    }

    /// <summary>Dropbox's timestamp format: whole seconds, UTC, a literal <c>Z</c>. A fraction is refused, so
    /// it is truncated; a local offset is normalised so two instances stamp one object identically.</summary>
    internal static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
