using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Uploads;

namespace Psps.Adapters.OneDrive;

/// <summary>Storage adapter over one OneDrive or SharePoint drive through Microsoft Graph (DS §7.4). Files
/// are stored as-is under a folder named after the partition root, mirroring the virtual tree (ADR-0002), so
/// the account stays browsable in OneDrive's own UI.
///
/// <para>Unlike the Drive adapter there is NO folder-id cache. Graph addresses an item either by id or by
/// path, and both are first-class — so a <see cref="ProviderRef"/> holds an id (it survives a move) while
/// everything path-shaped is addressed by path directly. The only thing the adapter remembers is which
/// folders it has already created, to keep a burst of uploads into one new folder from issuing a create
/// apiece.</para>
///
/// <para>Which checksum the partition speaks follows the DRIVE, not the object: business and
/// document-library drives report <c>quickXorHash</c>, personal ones <c>sha256Hash</c>. That is why
/// <see cref="OneDriveAdapterFactory"/> resolves the drive before building this adapter — a capability is a
/// promise about every object on the partition (ADR-0016).</para>
///
/// <para>Nothing is ever buffered: an upload streams the caller's forward-only content straight into the
/// request (see <see cref="OneDriveBodyStream"/>), which is also why the Polly pipeline only retries
/// requests without a body (DS §5.3).</para></summary>
internal sealed partial class OneDriveAdapter : IStorageAdapter
{
    private const string Provider = OneDriveErrors.Provider;

    /// <summary>Everything the adapter needs to build an <see cref="ObjectInfo"/> and nothing else.
    /// <c>$select</c> is not cosmetic on Graph: the default <c>driveItem</c> is dozens of properties, and
    /// asking for them costs latency on every listing page.</summary>
    internal const string SelectFields = "id,name,size,lastModifiedDateTime,fileSystemInfo,file,folder,eTag";

    /// <summary>What the drive probe asks for: which drive, of what kind, how full, and whose.</summary>
    internal const string DriveSelect = "id,driveType,quota,owner";

    private readonly OneDriveClient _client;
    private readonly OneDriveLimits _limits;
    private readonly OneDrivePipeline _pipeline;
    private readonly TimeProvider _time;
    private readonly int _maxErrorBodyBytes;

    /// <summary>The ceiling a copy-monitor poll's own <c>Retry-After</c> is clamped to — the resilience
    /// ladder's own <c>MaxDelay</c> (DS §7.4): a provider, or a proxy in front of one, asking for an hour
    /// must not hold a copy's poll loop for an hour, exactly as <see cref="OneDrivePipeline"/> already caps
    /// the retry ladder's own delay generator.</summary>
    private readonly TimeSpan _maxCopyPollWait;

    private readonly ILogger _logger;
    private readonly string _root;
    private readonly string? _hashKind;

    /// <summary>Full provider paths this adapter has already created (or found) a folder at, and a lock per
    /// path so the first of sixteen racing uploads is the only one that asks Graph. Graph itself serialises
    /// the race correctly — this is about not making fifteen pointless requests.</summary>
    private readonly ConcurrentDictionary<string, bool> _knownFolders = new(StringComparer.Ordinal);
    private readonly KeyedAsyncLock _folderLock = new();

    public OneDriveAdapter(
        OneDriveClient client,
        string rootName,
        string? driveType,
        OneDriveLimits limits,
        OneDriveResilienceOptions resilience,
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
        _hashKind = HashKindFor(driveType);
        _limits = limits;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _maxErrorBodyBytes = resilience.EffectiveMaxErrorBodyBytes;
        _maxCopyPollWait = resilience.MaxDelay;
        _pipeline = new OneDrivePipeline(resilience, timeProvider);
    }

    /// <summary>Exactly what DS §7.4 says, and nothing inferred.
    ///
    /// <para>No <see cref="AdapterCapabilities.CaseSensitive"/>: OneDrive matches names
    /// case-insensitively, so Core applies the same sibling guard it applies to Dropbox (DS §7.5), and every
    /// <see cref="ObjectInfo"/> this adapter builds therefore reports the PROVIDER's spelling of the name
    /// (DS §5).</para>
    ///
    /// <para><see cref="AdapterCapabilities.RequiresUploadLength"/> is set because Graph's fragment
    /// <c>Content-Range</c> must carry the object's total on every request, which an upload of unknown size
    /// (an S3 multipart upload, FS §5.5) can never supply. Placement filters such a partition out rather
    /// than failing the upload here (ADR-0023).</para>
    ///
    /// <para>The hash flag follows the drive: <c>quickXorHash</c> on business and document-library drives,
    /// <c>sha256Hash</c> on personal ones. A drive whose kind could not be established advertises
    /// neither — better no promise than a wrong one (ADR-0016).</para></summary>
    public AdapterCapabilities Capabilities =>
        AdapterCapabilities.ServerSideMove
        | AdapterCapabilities.ServerSideCopy
        | AdapterCapabilities.ReportsQuota
        | AdapterCapabilities.RangeRead
        | AdapterCapabilities.PreservesMtime
        | AdapterCapabilities.RequiresUploadLength
        | HashCapability(_hashKind);

    /// <summary>Which checksum a drive of this kind reports, or null when the kind is unknown. Personal
    /// drives fill <c>sha1Hash</c>/<c>sha256Hash</c>; business and document-library drives fill
    /// <c>quickXorHash</c> and nothing else (DS §7.6).</summary>
    internal static string? HashKindFor(string? driveType) => driveType switch
    {
        "personal" => ProviderHashKinds.Sha256,
        "business" or "documentLibrary" => ProviderHashKinds.QuickXor,
        _ => null,
    };

    /// <summary>One <c>GET {DriveRoot}</c> (DS §7.4): it proves the refresh token, the application
    /// registration and Graph's availability in a single cheap call, and brings the quota back with it. An
    /// outage is a report, not a failure — but a refused credential is thrown.
    ///
    /// <para>The distinction is <c>HealthService</c>'s, not this adapter's: a returned
    /// <c>HealthResult(Ok: false)</c> is counted towards the three-strikes breaker with
    /// <c>authFailure: false</c>, and only a THROWN <see cref="StorageAuthException"/> records
    /// <c>authFailure: true</c> and moves the partition to <c>unreachable</c> on the first failed sweep
    /// (FS §4.3). A revoked grant is exactly that case — no number of further samples will fix it, and the
    /// user has to re-authorise — so it must propagate rather than be flattened into a report.</para>
    ///
    /// <para><b>This is the one drive read that runs with <c>retry: false</c></b>, and it is the only one
    /// that should: a health check is a cadence-driven sample, not a request a user is waiting on. Against a
    /// dead account the retry ladder's backoff would dominate the whole check and push it towards
    /// <c>HealthService</c>'s own timeout, while telling us nothing the next sample would not.
    /// <see cref="GetQuotaAsync"/> reads the SAME document and DOES retry, because a caller is waiting on
    /// that one (DS §7.4). The circuit breaker observes both.</para></summary>
    public async Task<HealthResult> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            var drive = await ReadDriveAsync(_client, _pipeline, "check health", retry: false, _maxErrorBodyBytes, ct).ConfigureAwait(false);
            return new HealthResult(true, null, new QuotaInfo(drive.Total, drive.Used));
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

    /// <summary>The same Graph document <see cref="CheckHealthAsync"/> reads, but NOT the same retry policy:
    /// this one climbs the ladder. A quota read is not a sample — it is on the <c>partition add</c> path and
    /// in placement, where a caller is waiting on the answer and a transient <c>503</c> should be ridden out
    /// rather than failed (DS §7.4; Drive's <c>GetQuotaAsync</c> does the same). Both values are nullable: an
    /// unlimited drive reports neither.</summary>
    public async Task<QuotaInfo> GetQuotaAsync(CancellationToken ct)
    {
        var drive = await ReadDriveAsync(_client, _pipeline, "get quota", retry: true, _maxErrorBodyBytes, ct).ConfigureAwait(false);
        return new QuotaInfo(drive.Total, drive.Used);
    }

    /// <summary>Reads the drive document. Static because <see cref="OneDriveAdapterFactory"/> runs the same
    /// call BEFORE the adapter exists, to learn which hash the partition will speak.
    ///
    /// <para><paramref name="retry"/> is the caller's to choose, and the three callers choose differently:
    /// the health probe does not retry, the quota read and the factory's drive probe do — both of the latter
    /// are on a path where somebody is waiting for the answer.</para></summary>
    internal static async Task<GraphDrive> ReadDriveAsync(
        OneDriveClient client,
        OneDrivePipeline pipeline,
        string operation,
        bool retry,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        var url = client.DriveUri($"?$select={DriveSelect}");
        var body = await RequestAsync(
            client, pipeline, () => new HttpRequestMessage(HttpMethod.Get, url), retry, operation, maxErrorBodyBytes, ct).ConfigureAwait(false);

        return GraphJson.ReadDrive(body, operation);
    }

    public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
    {
        var item = await StatItemAsync(path, "stat object", ct).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        // DS §5: report the PROVIDER's own spelling of the name, not the one asked for — OneDrive matches
        // case-insensitively, and UploadPreparer's sibling guard has nothing else to compare against. The
        // partition root has no name of its own to report.
        return path.IsRoot
            ? new ObjectInfo(ProviderPath.Root, OneDriveRefs.ToRef(item.Id), IsFolder: true, 0, item.LastModified, null, null, null, item.ETag)
            : ToObjectInfo(path.Parent.Combine(Nfc.Of(item.Name)), item);
    }

    /// <summary>A plain <c>GET {ItemById}/content</c>, with the redirect followed by hand.
    ///
    /// <para>Graph answers with a <c>302</c> to a short-lived, pre-authenticated download URL that REFUSES
    /// an <c>Authorization</c> header — so automatic redirects are off on this client
    /// (<see cref="OneDriveAdapterFactory.HttpClientName"/>) and the <c>Location</c> is fetched with a bare request
    /// carrying the caller's <c>Range</c> and no bearer token. Both responses hold a connection until the
    /// returned stream is disposed, so both are handed to <see cref="OneDriveResponseStream"/>.</para></summary>
    public async Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct)
    {
        var itemId = OneDriveRefs.FromRef(@ref);
        var url = $"{_client.ItemById(itemId)}/content";

        var responses = await _pipeline.ExecuteAsync(
            token => FetchContentAsync(url, range, token),
            retry: true,
            "open object",
            ct).ConfigureAwait(false);

        // Opening the body happens after the pipeline has returned, so it is outside the pipeline's mapping
        // and needs its own: a connection that dies between the headers and the first byte would otherwise
        // leave a raw transport exception — and responses still holding connections — escaping an adapter
        // that is only ever allowed to throw StorageException (DS §5.4).
        Stream body;
        try
        {
            body = await responses[^1].Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            GraphRequests.DisposeAll(responses);
            throw OneDriveErrors.Map(ex, "open object");
        }
        catch
        {
            GraphRequests.DisposeAll(responses);
            throw;
        }

        return new OneDriveResponseStream(body, responses);
    }

    /// <summary>A single <c>PUT {ItemByPath}:/content</c> carrying the caller's stream, hashed as it goes
    /// past with the drive's own algorithm and checked against what Graph reports back (DS §7.4).
    ///
    /// <para>Above <see cref="OneDriveLimits.SimpleMax"/> Graph wants an upload session, and the put is
    /// driven through one by <see cref="PutResumableAsync"/> (<c>OneDriveAdapter.Upload.cs</c>).</para>
    ///
    /// <para>Graph's simple upload carries no metadata at all, so <see cref="PutOptions.Mtime"/> — the one
    /// thing <see cref="AdapterCapabilities.PreservesMtime"/> promises — is stamped by a following
    /// <c>PATCH</c>, and only when the caller named one. <see cref="PutOptions.UserMeta"/> is deliberately
    /// not persisted: the index holds it losslessly and Graph's own property bags do not (the DS §7.3
    /// ruling, which applies here for the same reason).</para></summary>
    public async Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        if (path.IsRoot)
        {
            throw new StorageException(Provider, "put object failed: the partition root is a folder.");
        }

        if (length > _limits.SimpleMax)
        {
            return await PutResumableAsync(path, content, length, options, ct).ConfigureAwait(false);
        }

        var hasher = OneDriveHasher.For(_hashKind);
        var body = new OneDriveBodyStream(content, length, hasher);
        var url = _client.PathResource(Full(path), "content", "?@microsoft.graph.conflictBehavior=replace");

        string responseBody;
        try
        {
            responseBody = await _pipeline.ExecuteAsync(
                token => SendAsync(() => GraphRequests.Upload(url, body, length, options.ContentType), replayable: false, "put object", token),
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
                $"content length mismatch: expected {GraphRequests.Format(length)} got {GraphRequests.Format(body.BytesRead)}.");
        }

        await body.DrainAsync("content", ct).ConfigureAwait(false);

        var item = GraphJson.ReadItem(responseBody, "put object");
        var providerHash = ProviderHashOf(item, _hashKind);

        if (providerHash is not null && hasher is not null && !hasher.Matches(providerHash, hasher.Finish()))
        {
            throw new StorageException(Provider, $"the object's {hasher.Kind} hash does not match the uploaded content.");
        }

        var stamped = options.Mtime is { } mtime
            ? await StampMtimeAsync(item.Id, mtime, ct).ConfigureAwait(false)
            : null;

        return new PutResult(
            OneDriveRefs.ToRef(item.Id),
            length,
            Md5: null,
            item.Sha256Hash,
            providerHash,
            stamped?.ETag ?? item.ETag,
            providerHash is null ? null : _hashKind);
    }

    /// <summary>Graph's <c>PATCH</c> moves and renames in one request. It is sent with
    /// <c>@microsoft.graph.conflictBehavior: fail</c>, never <c>replace</c>: Graph matches names
    /// case-insensitively, so a server-side replace of <c>report.txt</c> could overwrite a different file
    /// called <c>Report.txt</c> without the adapter ever seeing it. An occupied destination therefore comes
    /// back <c>nameAlreadyExists</c>, and <see cref="ClearDestinationAsync"/> judges the occupant: a FILE
    /// carrying exactly the destination name is content the caller asked to replace (ADR-0021), so it is
    /// deleted and the <c>PATCH</c> tried once more. An occupant named differently only by case, or a
    /// FOLDER, is refused and nothing is deleted. An occupant that is the moved item itself, under exactly
    /// the destination name, means a pipeline-retried <c>PATCH</c> met its own earlier success: the move is
    /// done. Both attempts — the first, and the one after a clearing — run through that judgement, and the
    /// name is never cleared twice.</summary>
    public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var itemId = OneDriveRefs.FromRef(@ref);
        var url = _client.ItemById(itemId);

        string responseBody;
        for (var cleared = false; ; cleared = true)
        {
            try
            {
                responseBody = await PatchAsync(url, MoveBody(to), "move object", ct).ConfigureAwait(false);
                break;
            }
            catch (StorageConflictException)
            {
                switch (await ClearDestinationAsync(to, itemId, "move object", mayDelete: !cleared, ct).ConfigureAwait(false))
                {
                    case Clearance.Vacant:
                    case Clearance.Occupied:
                        throw; // nothing occupies the name, or it was cleared once already: the provider's conflict.
                    case Clearance.HeldBySource:
                        ForgetFolder(to);
                        return new TransferResult(OneDriveRefs.ToRef(itemId));
                }
            }
        }

        var item = GraphJson.ReadItem(responseBody, "move object");

        // The moved object may itself be a folder, and anything the memo knew under its new path is now
        // guesswork.
        ForgetFolder(to);

        // A move preserves the object, so its checksum is the one the caller already holds: null means
        // "unchanged — keep what you had" (ADR-0016), and an extra request to re-read it is forbidden.
        return new TransferResult(OneDriveRefs.ToRef(item.Id));
    }

    /// <summary>Graph's copy is ASYNCHRONOUS: <c>POST {ItemById}/copy</c> answers <c>202</c> with a monitor
    /// URL, and the new item's id only appears once that monitor says <c>completed</c>. The destination is
    /// cleared first, by the same ADR-0021 rule <see cref="MoveAsync"/> follows — here proactively, because
    /// a name collision would otherwise surface minutes later as a failed monitor rather than as a refusal.
    /// The copy itself still carries <c>conflictBehavior: fail</c>, so a name taken in between is never
    /// overwritten server-side. A copy whose destination is held by its own source is refused rather than
    /// clearing the source.</summary>
    public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var itemId = OneDriveRefs.FromRef(@ref);

        if (await ClearDestinationAsync(to, itemId, "copy object", mayDelete: true, ct).ConfigureAwait(false) == Clearance.HeldBySource)
        {
            throw new StorageException(Provider, "copy object failed: the destination is the source itself.");
        }

        var monitor = await StartCopyAsync(itemId, to, ct).ConfigureAwait(false);
        var newId = await AwaitCopyAsync(monitor, ct).ConfigureAwait(false);

        ForgetFolder(to);

        return new TransferResult(OneDriveRefs.ToRef(newId));
    }

    /// <summary>Idempotent: an item that is already gone is a successful delete. Graph moves the item to the
    /// drive's own recycle bin, which is documented but never relied on — ps-ps keeps its own trash so the
    /// semantics are the same on every provider (FS §7).</summary>
    public async Task DeleteAsync(ProviderRef @ref, CancellationToken ct)
    {
        var itemId = OneDriveRefs.FromRef(@ref);

        try
        {
            await RequestAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, _client.ItemById(itemId)),
                retry: true,
                "delete object",
                ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            // Already gone.
        }
    }

    /// <summary><c>mkdir -p</c> over Graph: each missing level is created with
    /// <c>@microsoft.graph.conflictBehavior: fail</c>, and a <c>409 nameAlreadyExists</c> is SUCCESS — Graph
    /// serialises the race itself, and that answer means somebody got there first.
    ///
    /// <para>... but only when what got there first is spelled EXACTLY as asked (ADR-0025). Graph matches
    /// names case-insensitively, so <c>nameAlreadyExists</c> for <c>Docs</c> may mean a folder called
    /// <c>docs</c>, a different folder in ps-ps' tree; accepting it would silently merge the two. For a level
    /// below the partition root the existing item is therefore statted and its own name compared with the
    /// requested segment ordinally (both NFC): a case-only match is a <see cref="StorageConflictException"/>,
    /// and nothing below it is created. The partition root's own segments are the operator's configuration,
    /// not a ps-ps name, and are not judged.</para>
    ///
    /// <para>What the lock and the memo buy is request count, not correctness: sixteen uploads racing into
    /// one new folder issue one create per level between them instead of sixteen.</para></summary>
    public async Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
    {
        var parent = "";
        var levels = Levels(folder).ToList();
        var firstFolderLevel = levels.Count - folder.Segments.Length;
        var index = 0;

        foreach (var level in levels)
        {
            if (!_knownFolders.ContainsKey(level))
            {
                using (await _folderLock.AcquireAsync(level, ct).ConfigureAwait(false))
                {
                    if (!_knownFolders.ContainsKey(level))
                    {
                        var created = await CreateFolderAsync(parent, NameOf(level), ct).ConfigureAwait(false);
                        if (!created && index >= firstFolderLevel)
                        {
                            await EnsureExactSpellingAsync(ProviderPath.Parse(string.Join('/', folder.Segments.Take(index - firstFolderLevel + 1))), ct)
                                .ConfigureAwait(false);
                        }

                        _knownFolders[level] = true;
                    }
                }
            }

            parent = level;
            index++;
        }
    }

    /// <summary>ADR-0025: the folder Graph says already holds <paramref name="folder"/>'s name must carry
    /// exactly that name. A refusal names neither the path nor a token: it travels out to the API
    /// surface.</summary>
    private async Task EnsureExactSpellingAsync(ProviderPath folder, CancellationToken ct)
    {
        var existing = await StatItemAsync(folder, "create folder", ct).ConfigureAwait(false);
        if (existing is not null && !string.Equals(Nfc.Of(existing.Name), folder.Name, StringComparison.Ordinal))
        {
            throw new StorageConflictException(
                Provider,
                "create folder failed: the folder name differs from an existing object's only by case, and the provider treats the two as one name.");
        }
    }

    /// <summary>Removes the folder when nothing lives in it. Never throws (DS §5.2): a folder that is not
    /// empty, or a provider hiccup, simply leaves it alone.</summary>
    public async Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct)
    {
        if (folder.IsRoot)
        {
            return; // the partition root outlives the objects in it.
        }

        var full = Full(folder);

        try
        {
            var page = await RequestAsync(
                () => new HttpRequestMessage(HttpMethod.Get, _client.PathResource(full, "children", "?$top=1")),
                retry: true,
                "list folder",
                ct).ConfigureAwait(false);

            var (children, _) = GraphJson.ReadChildren(page, "list folder");
            if (children.Count > 0)
            {
                return;
            }

            await RequestAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, _client.ItemByPath(full)),
                retry: true,
                "delete folder",
                ct).ConfigureAwait(false);

            ForgetFolder(folder);
        }
        catch (StorageException ex)
        {
            // Best effort, per the contract: an empty-folder cleanup never fails a caller's operation.
            _logger.LogDebug(ex, "Leaving the OneDrive folder {ProviderPath} in place.", folder.Value);
        }
    }

    /// <summary>Gives back everything this adapter built: the Graph client (and with it the access token it
    /// was holding) and the Polly pipeline, whose concurrency limiter is this partition's alone.</summary>
    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _pipeline.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- request plumbing ---------------------------------------------------

    /// <summary>One authenticated Graph call through the pipeline, returning the response body. Static so
    /// the factory can make the drive probe before an adapter exists — which is also why
    /// <paramref name="maxErrorBodyBytes"/> is a parameter rather than an instance field: the factory has no
    /// adapter, and therefore no resilience-configured cap, to read one from.</summary>
    private static async Task<string> RequestAsync(
        OneDriveClient client,
        OneDrivePipeline pipeline,
        Func<HttpRequestMessage> build,
        bool retry,
        string operation,
        int maxErrorBodyBytes,
        CancellationToken ct) =>
        await pipeline.ExecuteAsync(
            token => SendAsync(client, build, replayable: true, operation, maxErrorBodyBytes, token),
            retry,
            operation,
            ct).ConfigureAwait(false);

    /// <summary>Fetched under <see cref="HttpCompletionOption.ResponseHeadersRead"/> — never
    /// <c>ResponseContentRead</c>, which would have <c>HttpClient</c> buffer the WHOLE body (up to
    /// <c>MaxResponseContentBufferSize</c>, 2 GiB by default, on every named client here) before either
    /// <see cref="OneDriveErrors.ReadBoundedStringAsync"/> or this method's own read ever runs, defeating the
    /// cap entirely for a misbehaving proxy's megabyte error page. The send's own attempt gate is gone the
    /// moment headers arrive, so reading the body — success or bounded error — opens a fresh one on the same
    /// clock and timeout, rather than trusting the bare caller token alone.</summary>
    private static async Task<string> SendAsync(
        OneDriveClient client,
        Func<HttpRequestMessage> build,
        bool replayable,
        string operation,
        int maxErrorBodyBytes,
        CancellationToken ct)
    {
        using var response = await client
            .SendAsync(build, replayable, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        using var read = TimedGate.Armed(ct, client.Time, client.AttemptTimeout);

        if (!response.IsSuccessStatusCode)
        {
            throw await OneDriveErrors.FromResponseAsync(response, operation, client.Time, maxErrorBodyBytes, read.Token).ConfigureAwait(false);
        }

        return await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);
    }

    private Task<string> SendAsync(Func<HttpRequestMessage> build, bool replayable, string operation, CancellationToken ct) =>
        SendAsync(_client, build, replayable, operation, _maxErrorBodyBytes, ct);

    private Task<string> RequestAsync(Func<HttpRequestMessage> build, bool retry, string operation, CancellationToken ct) =>
        RequestAsync(_client, _pipeline, build, retry, operation, _maxErrorBodyBytes, ct);

    private Task<string> PatchAsync(string url, JsonObject payload, string operation, CancellationToken ct) =>
        RequestAsync(() => GraphRequests.Json(HttpMethod.Patch, url, payload), retry: true, operation, ct);

    // ---- operations, in pieces ----------------------------------------------

    private async Task<IReadOnlyList<HttpResponseMessage>> FetchContentAsync(string url, ByteRange? range, CancellationToken ct)
    {
        var responses = new List<HttpResponseMessage>(2);

        try
        {
            var first = await _client.SendAsync(
                () => GraphRequests.Ranged(new HttpRequestMessage(HttpMethod.Get, url), range),
                replayable: true,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            responses.Add(first);

            if (GraphRequests.IsRedirect(first.StatusCode) && first.Headers.Location is { } location)
            {
                // The pre-authenticated download URL refuses an Authorization header, so this one goes over
                // the raw client — same Range, no bearer token.
                using var follow = GraphRequests.Ranged(new HttpRequestMessage(HttpMethod.Get, location), range);
                var second = await _client
                    .SendRawAsync(follow, HttpCompletionOption.ResponseHeadersRead, bounded: true, ct)
                    .ConfigureAwait(false);
                responses.Add(second);
            }

            var last = responses[^1];
            if (!last.IsSuccessStatusCode)
            {
                using var read = TimedGate.Armed(ct, _client.Time, _client.AttemptTimeout);
                throw await OneDriveErrors.FromResponseAsync(last, "open object", _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
            }

            return responses;
        }
        catch
        {
            GraphRequests.DisposeAll(responses);
            throw;
        }
    }

    private async Task<GraphItem?> StatItemAsync(ProviderPath path, string operation, CancellationToken ct)
    {
        var url = $"{_client.ItemByPath(Full(path))}?$select={SelectFields}";

        try
        {
            var body = await RequestAsync(() => new HttpRequestMessage(HttpMethod.Get, url), retry: true, operation, ct).ConfigureAwait(false);
            return GraphJson.ReadItem(body, operation);
        }
        catch (StorageNotFoundException)
        {
            return null;
        }
    }

    private async Task<GraphItem?> StampMtimeAsync(string itemId, DateTimeOffset mtime, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["fileSystemInfo"] = new JsonObject { ["lastModifiedDateTime"] = GraphRequests.Rfc3339(mtime) },
        };

        var body = await PatchAsync(_client.ItemById(itemId), payload, "stamp mtime", ct).ConfigureAwait(false);
        return GraphJson.ReadItem(body, "stamp mtime");
    }

    /// <summary>What <see cref="ClearDestinationAsync"/> found at a destination name.</summary>
    private enum Clearance
    {
        /// <summary>Nothing holds the name.</summary>
        Vacant,

        /// <summary>A different file held exactly the name, and it has been deleted.</summary>
        Cleared,

        /// <summary>The transfer's own source holds exactly the name.</summary>
        HeldBySource,

        /// <summary>A different file holds exactly the name, and the caller did not allow a delete.</summary>
        Occupied,
    }

    /// <summary>Makes room at a destination name, and says what it found. Graph resolves the path
    /// case-insensitively, so the occupant's own name is compared with the destination's ordinally (both in
    /// NFC) before anything else is decided:
    /// <list type="bullet">
    /// <item>spelled differently (<c>Report.txt</c> for <c>report.txt</c>) — a DIFFERENT name in ps-ps' tree,
    /// which the caller never asked to replace, so the transfer is refused as a conflict and nothing is
    /// deleted. That holds when the occupant is the source itself too: a case-only rename Graph refused is
    /// not a rename that happened;</item>
    /// <item>the source itself, spelled exactly — reported, never deleted;</item>
    /// <item>a FOLDER — never cleared, because deleting it would take its whole subtree; refused;</item>
    /// <item>a different FILE spelled exactly — content the caller asked to replace (ADR-0021, named in FS
    /// §7's closed list): deleted by id, unless <paramref name="mayDelete"/> is false (the name was cleared
    /// once already), when it is only reported.</item>
    /// </list>
    /// A refusal names neither the path nor a token: it travels out to the API surface, and the conflict is
    /// fully described without them.</summary>
    private async Task<Clearance> ClearDestinationAsync(ProviderPath to, string sourceId, string operation, bool mayDelete, CancellationToken ct)
    {
        var occupant = await StatItemAsync(to, operation, ct).ConfigureAwait(false);
        if (occupant is null)
        {
            return Clearance.Vacant;
        }

        if (!string.Equals(Nfc.Of(occupant.Name), to.Name, StringComparison.Ordinal))
        {
            throw new StorageConflictException(
                Provider,
                $"{operation} failed: the destination name differs from an existing object's only by case, and the provider treats the two as one name; nothing was replaced.");
        }

        if (string.Equals(occupant.Id, sourceId, StringComparison.Ordinal))
        {
            return Clearance.HeldBySource;
        }

        if (occupant.IsFolder)
        {
            throw new StorageException(
                Provider,
                $"{operation} failed: a folder already occupies the destination name, and a folder is never cleared (ADR-0021).");
        }

        if (!mayDelete)
        {
            return Clearance.Occupied;
        }

        await DeleteAsync(OneDriveRefs.ToRef(occupant.Id), ct).ConfigureAwait(false);
        return Clearance.Cleared;
    }

    private async Task<Uri> StartCopyAsync(string itemId, ProviderPath to, CancellationToken ct)
    {
        var url = $"{_client.ItemById(itemId)}/copy";
        var payload = new JsonObject
        {
            ["parentReference"] = ParentReference(to.Parent),
            ["name"] = to.Name,
            ["@microsoft.graph.conflictBehavior"] = "fail",
        };

        return await _pipeline.ExecuteAsync(
            async token =>
            {
                using var response = await _client
                    .SendAsync(() => GraphRequests.Json(HttpMethod.Post, url, payload), replayable: true, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);
                    throw await OneDriveErrors.FromResponseAsync(response, "copy object", _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                }

                return response.Headers.Location
                    ?? throw new StorageException(Provider, "copy object failed: the provider accepted the copy but named no monitor URL.");
            },
            retry: true,
            "copy object",
            ct).ConfigureAwait(false);
    }

    /// <summary>Polls the copy monitor until Graph says the copy finished. The monitor URL is
    /// pre-authenticated, so it is fetched with no bearer token. A transient failure of the MONITOR is not a
    /// failure of the copy — the copy is still running at the provider — so it costs an attempt rather than
    /// the operation; running out of attempts is reported as an outage, because ps-ps genuinely does not
    /// know whether the object exists.</summary>
    private async Task<string> AwaitCopyAsync(Uri monitor, CancellationToken ct)
    {
        // The wait before the NEXT poll. Ordinarily the limits' own cadence; a poll that failed with a
        // Retry-After overrides it for one iteration — Graph's own number beats a guess, exactly as it does
        // for the retry ladder (DS §7.4) — and the ordinary cadence resumes once a poll succeeds.
        var wait = _limits.CopyPollInterval;

        for (var attempt = 0; attempt < _limits.CopyPollAttempts; attempt++)
        {
            if (attempt > 0 && wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            }

            GraphCopyStatus status;
            try
            {
                var body = await _pipeline.ExecuteAsync(
                    async token =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, monitor);
                        using var response = await _client
                            .SendRawAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded: true, token)
                            .ConfigureAwait(false);

                        using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);

                        if (!response.IsSuccessStatusCode)
                        {
                            throw await OneDriveErrors.FromResponseAsync(response, "copy object", _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                        }

                        return await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);
                    },
                    retry: false,
                    "copy object",
                    ct).ConfigureAwait(false);

                status = GraphJson.ReadCopyStatus(body, "copy object");
            }
            catch (Exception ex) when (ex is StorageRateLimitedException or StorageUnavailableException)
            {
                _logger.LogDebug(ex, "A OneDrive copy monitor poll failed; the copy itself may still be running.");

                // Graph's own number beats a guess (DS §7.4) — but a provider, or a proxy in front of one,
                // asking for an hour must not hold this poll loop for an hour: clamped at the SAME ceiling
                // the retry ladder's own delay generator uses.
                wait = OneDriveErrors.RetryAfter(ex) is { } retryAfter
                    ? (retryAfter > _maxCopyPollWait ? _maxCopyPollWait : retryAfter)
                    : _limits.CopyPollInterval;
                continue;
            }

            wait = _limits.CopyPollInterval;

            switch (status.Status)
            {
                case "completed":
                    return status.ResourceId
                        ?? throw new StorageException(Provider, "copy object failed: the provider reported a completed copy with no item id.");
                case "failed":
                    throw new StorageException(
                        Provider,
                        $"copy object failed: the provider abandoned the copy ({status.ErrorMessage ?? "no reason given"}).");
                default:
                    continue;
            }
        }

        throw new StorageUnavailableException(Provider, "copy object failed: the provider did not finish the copy in time.");
    }

    /// <summary>Creates one folder level; true when it was created, false when Graph answered
    /// <c>nameAlreadyExists</c> (something already holds the name — see <see cref="EnsureFolderAsync"/> for
    /// what is then checked).</summary>
    private async Task<bool> CreateFolderAsync(string parent, string name, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["name"] = name,
            ["folder"] = new JsonObject(),
            ["@microsoft.graph.conflictBehavior"] = "fail",
        };

        try
        {
            await RequestAsync(
                () => GraphRequests.Json(HttpMethod.Post, _client.PathResource(parent, "children"), payload),
                retry: true,
                "create folder",
                ct).ConfigureAwait(false);
            return true;
        }
        catch (StorageConflictException ex) when (OneDriveErrors.HasCode(ex, "nameAlreadyExists"))
        {
            // Somebody created it first, which is exactly what mkdir -p wants. Narrowed to THIS code rather
            // than to the 409 status: `resourceModified` and `resourceLocked` are also conflicts, and
            // neither of them means the folder is now there.
            return false;
        }
    }

    // ---- shaping ------------------------------------------------------------

    /// <summary>The drive-relative path of a provider path: everything this partition owns lives under its
    /// root folder (ADR-0002).</summary>
    internal string Full(ProviderPath path) => path.IsRoot ? _root : $"{_root}/{path.Value}";

    /// <summary>Every folder level from the drive root down to <paramref name="folder"/>, as full
    /// drive-relative paths. The partition root is walked segment by segment too, because it may itself be
    /// nested (<c>team/ps-ps</c>) and <c>team</c> then has to be created first.</summary>
    private IEnumerable<string> Levels(ProviderPath folder)
    {
        var current = "";

        foreach (var segment in Full(folder).Split('/'))
        {
            current = current.Length == 0 ? segment : $"{current}/{segment}";
            yield return current;
        }
    }

    /// <summary>Drops a path and everything under it from the folder memo, after something has happened
    /// that may have moved, replaced or removed a folder there. The memo only ever saves requests, so
    /// forgetting too much costs a create that answers <c>nameAlreadyExists</c>; remembering a folder that
    /// is no longer there would cost an upload.</summary>
    private void ForgetFolder(ProviderPath folder)
    {
        var full = Full(folder);
        var prefix = $"{full}/";

        _knownFolders.TryRemove(full, out _);

        foreach (var key in _knownFolders.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _knownFolders.TryRemove(key, out _);
            }
        }
    }

    private static string NameOf(string fullPath)
    {
        var at = fullPath.LastIndexOf('/');
        return at < 0 ? fullPath : fullPath[(at + 1)..];
    }

    /// <summary><c>fail</c>, never <c>replace</c>: every overwrite goes through
    /// <see cref="ClearDestinationAsync"/>, which is the only place that can tell an exact-name occupant from
    /// one Graph matched case-insensitively.</summary>
    private JsonObject MoveBody(ProviderPath to) => new()
    {
        ["parentReference"] = ParentReference(to.Parent),
        ["name"] = to.Name,
        ["@microsoft.graph.conflictBehavior"] = "fail",
    };

    /// <summary>Names a destination folder the way Graph's <c>itemReference</c> wants it: a path rooted at
    /// the DRIVE (not at the request URL), plus the drive id when the partition named one.</summary>
    private JsonObject ParentReference(ProviderPath folder)
    {
        var reference = new JsonObject { ["path"] = _client.ParentReferencePath(Full(folder)) };

        if (_client.DriveId is { Length: > 0 } driveId)
        {
            reference["driveId"] = driveId;
        }

        return reference;
    }

    internal ObjectInfo ToObjectInfo(ProviderPath path, GraphItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var providerHash = ProviderHashOf(item, _hashKind);

        return new ObjectInfo(
            path,
            OneDriveRefs.ToRef(item.Id),
            item.IsFolder,
            item.Size,
            item.LastModified,
            Md5: null,
            item.Sha256Hash,
            providerHash,
            item.ETag,
            providerHash is null ? null : _hashKind);
    }

    /// <summary>The object's checksum OF THE KIND THIS PARTITION SPEAKS, and no other: recording a hash
    /// whose kind the partition does not advertise would make every later scrub compare the wrong
    /// thing (ADR-0016). Static because <see cref="OneDriveUploadSession"/> builds its own
    /// <see cref="PutResult"/> and has to apply the same rule.</summary>
    internal static string? ProviderHashOf(GraphItem item, string? hashKind) => hashKind switch
    {
        ProviderHashKinds.QuickXor => item.QuickXorHash is { Length: > 0 } quickXor ? quickXor : null,
        ProviderHashKinds.Sha256 => item.Sha256Hash is { Length: > 0 } sha256 ? sha256 : null,
        _ => null,
    };

    private static AdapterCapabilities HashCapability(string? hashKind) => hashKind switch
    {
        ProviderHashKinds.QuickXor => AdapterCapabilities.ProviderQuickXor,
        ProviderHashKinds.Sha256 => AdapterCapabilities.ProviderSha256,
        _ => AdapterCapabilities.None,
    };

}
