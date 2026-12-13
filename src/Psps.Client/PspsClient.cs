using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Psps.Core.Abstractions.Storage;

namespace Psps.Client;

/// <summary>Options for <see cref="PspsClient.UploadAsync"/> (contracts.md "CLI shapes" / Task 7 brief).</summary>
public sealed record UploadOptions(
    string? ContentType = null,
    DateTimeOffset? Mtime = null,
    string? Sha256 = null,
    string? Partition = null,
    bool FailIfExists = false);

/// <summary>Result of a successful download: <paramref name="Content"/> is owned by the caller and MUST be
/// disposed — disposing it also disposes the underlying <see cref="HttpResponseMessage"/>.</summary>
public sealed record DownloadResponse(
    Stream Content,
    long Length,
    string ETag,
    string Sha256,
    string Partition,
    string ContentType,
    DateTimeOffset LastModified,
    bool IsPartial);

/// <summary>Result of a successful upload.</summary>
public sealed record UploadResult(NodeModel Node, bool Created);

/// <summary>Typed REST client for ps-ps (Task 7 brief / contracts.md "CLI shapes"). The caller owns
/// <paramref name="http"/> — set its <see cref="HttpClient.BaseAddress"/> and bearer token before use (or use
/// <see cref="CreateHttpClient"/>) and dispose it when done. Every non-2xx response throws
/// <see cref="PspsApiException"/>.</summary>
public sealed class PspsClient(HttpClient http)
{
    /// <summary>Builds an <see cref="HttpClient"/> pointed at <paramref name="server"/> with the given bearer
    /// <paramref name="key"/> (no <c>Authorization</c> header when null or empty).</summary>
    public static HttpClient CreateHttpClient(string server, string? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(server);

        var baseAddress = server.EndsWith('/') ? server : server + "/";
        var client = new HttpClient { BaseAddress = new Uri(baseAddress) };
        if (!string.IsNullOrEmpty(key))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return client;
    }

    public Task<StatusModel> GetStatusAsync(CancellationToken ct) =>
        SendJsonAsync<StatusModel>(HttpMethod.Get, "v1/status", null, ct);

    public Task<PageModel<NodeModel>> ListAsync(string path, bool recursive, string? cursor, int? limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);

        var uri = $"v1/files?path={Uri.EscapeDataString(path)}&recursive={(recursive ? "true" : "false")}";
        if (cursor is not null)
        {
            uri += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        if (limit is not null)
        {
            uri += $"&limit={limit.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        return SendJsonAsync<PageModel<NodeModel>>(HttpMethod.Get, uri, null, ct);
    }

    public Task<NodeModel> StatAsync(string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        return SendJsonAsync<NodeModel>(HttpMethod.Get, StatUri(path), null, ct);
    }

    /// <summary>Streams a file's content. The returned <see cref="DownloadResponse.Content"/> uses
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> so the body is never buffered in memory; the
    /// caller MUST dispose it.</summary>
    public async Task<DownloadResponse> DownloadAsync(string path, ByteRange? range, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);

        using var request = new HttpRequestMessage(HttpMethod.Get, ContentUri(path));
        if (range is { } r)
        {
            request.Headers.Range = new RangeHeaderValue(r.Start, r.End);
        }

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
            }
        }

        var isPartial = response.StatusCode == HttpStatusCode.PartialContent;
        var length = response.Content.Headers.ContentLength ?? 0;
        var etag = response.Headers.ETag?.Tag ?? "";
        var sha256 = GetHeader(response.Headers, "X-Psps-Sha256") ?? "";
        var partition = GetHeader(response.Headers, "X-Psps-Partition") ?? "";
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        var lastModified = response.Content.Headers.LastModified ?? DateTimeOffset.UtcNow;

        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new DownloadResponse(new ResponseOwnedStream(stream, response), length, etag, sha256, partition, contentType, lastModified, isPartial);
    }

    /// <summary>Single-shot upload (M1; resumable arrives in M3 per constraints.md). Streams
    /// <paramref name="content"/> without buffering it whole; <paramref name="length"/> is sent as
    /// <c>Content-Length</c> (required — the server returns 411 without it).</summary>
    public async Task<UploadResult> UploadAsync(string path, Stream content, long length, UploadOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        using var request = new HttpRequestMessage(HttpMethod.Put, ContentUri(path));
        var streamContent = new StreamContent(content);
        streamContent.Headers.ContentLength = length;
        if (options.ContentType is not null)
        {
            streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse(options.ContentType);
        }

        request.Content = streamContent;

        if (options.Sha256 is not null)
        {
            request.Headers.Add("X-Psps-Sha256", options.Sha256);
        }

        if (options.Partition is not null)
        {
            request.Headers.Add("X-Psps-Partition", options.Partition);
        }

        if (options.Mtime is not null)
        {
            request.Headers.Add("X-Psps-Mtime", options.Mtime.Value.ToString("O", CultureInfo.InvariantCulture));
        }

        if (options.FailIfExists)
        {
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        var node = await ReadJsonAsync<NodeModel>(response, ct).ConfigureAwait(false);
        return new UploadResult(node, response.StatusCode == HttpStatusCode.Created);
    }

    /// <summary><c>POST /v1/uploads</c> (FS §6.2): opens a resumable session. The returned
    /// <see cref="UploadBeginModel.PartSize"/> is the server's, not a request — every part but the last must
    /// be exactly that many bytes.</summary>
    public Task<UploadBeginModel> BeginUploadAsync(BeginUploadModel begin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(begin);

        var body = new
        {
            path = begin.Path,
            size = begin.Size,
            sha256 = begin.Sha256,
            contentType = begin.ContentType,
            mtime = begin.Mtime?.ToString("O", CultureInfo.InvariantCulture),
            partition = begin.Partition,
            overwrite = begin.Overwrite,
        };

        return SendJsonAsync<UploadBeginModel>(HttpMethod.Post, "v1/uploads", body, ct);
    }

    /// <summary><c>PUT /v1/uploads/{id}/parts/{n}</c>: streams exactly <paramref name="length"/> bytes of
    /// <paramref name="content"/> as one part. Parts must be sent in order unless the server has buffer budget
    /// to spare; an out-of-order part that cannot be buffered comes back as <c>PartOutOfOrder</c> (409) whose
    /// <c>details.nextPart</c> says where to resume.</summary>
    public async Task<UploadPartModel> UploadPartAsync(string uploadId, int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        ArgumentNullException.ThrowIfNull(content);

        using var request = new HttpRequestMessage(HttpMethod.Put, PartUri(uploadId, partNumber));
        var streamContent = new StreamContent(content);
        streamContent.Headers.ContentLength = length;
        request.Content = streamContent;

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        return await ReadJsonAsync<UploadPartModel>(response, ct).ConfigureAwait(false);
    }

    public Task<UploadStatusModel> GetUploadAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);
        return SendJsonAsync<UploadStatusModel>(HttpMethod.Get, $"v1/uploads/{Uri.EscapeDataString(uploadId)}", null, ct);
    }

    /// <summary>The caller's own sessions; <paramref name="all"/> (admin only) lists every session.</summary>
    public async Task<IReadOnlyList<UploadStatusModel>> ListUploadsAsync(bool all, CancellationToken ct)
    {
        var list = await SendJsonAsync<UploadListModel>(HttpMethod.Get, $"v1/uploads?all={(all ? "true" : "false")}", null, ct).ConfigureAwait(false);
        return list.Items;
    }

    /// <summary><c>POST /v1/uploads/{id}/complete</c>: assembles the object and commits it.
    /// <paramref name="sha256"/>, when given, must match what the forwarded bytes hashed to or the server
    /// answers 422 <c>ChecksumMismatch</c> and destroys the session.</summary>
    public async Task<UploadResult> CompleteUploadAsync(string uploadId, string? sha256, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/uploads/{Uri.EscapeDataString(uploadId)}/complete")
        {
            Content = JsonContent.Create(new { sha256 }, options: ClientJson.Options),
        };

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        var node = await ReadJsonAsync<NodeModel>(response, ct).ConfigureAwait(false);
        return new UploadResult(node, response.StatusCode == HttpStatusCode.Created);
    }

    public async Task AbortUploadAsync(string uploadId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);

        using var response = await http.DeleteAsync($"v1/uploads/{Uri.EscapeDataString(uploadId)}", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Moves a file or a folder. A folder move over a subtree that holds files is a JOB (FS §3.3):
    /// the server answers <c>202</c> and the result carries <c>Job</c> instead of <c>Node</c>, which the
    /// caller follows with <see cref="WaitForJobAsync"/> or <see cref="WatchJobAsync"/>.</summary>
    public Task<NodeOrJobModel> MoveAsync(string from, string to, bool overwrite, CancellationToken ct) =>
        SendNodeOrJobAsync("v1/files/move", new { from, to, overwrite }, ct);

    /// <inheritdoc cref="MoveAsync"/>
    public Task<NodeOrJobModel> CopyAsync(string from, string to, bool overwrite, CancellationToken ct) =>
        SendNodeOrJobAsync("v1/files/copy", new { from, to, overwrite }, ct);

    /// <summary>Moves one file's content to another partition (FS §9, admin). Always a job — real bytes cross
    /// two providers — which the caller follows with <see cref="WaitForJobAsync"/> or
    /// <see cref="WatchJobAsync"/>; the file stays readable at the same path throughout.</summary>
    public async Task<JobModel> MigrateAsync(string path, string toPartition, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(toPartition);

        var outcome = await SendNodeOrJobAsync("v1/files/migrate", new { path, toPartition }, ct).ConfigureAwait(false);
        return outcome.Job ?? throw new PspsApiException(
            HttpStatusCode.Accepted, "Internal", "the server answered a migrate without a job", null, null);
    }

    /// <summary>Creates a node at <paramref name="path"/> referencing content the server already stores
    /// (FS §8.1) — no bytes are transferred. Throws <c>PspsApiException</c> with code <c>BlobNotFound</c>
    /// (404) when nothing stored matches, which is the caller's cue to upload normally — including when the
    /// server has <c>dedup.mode: off</c>.
    ///
    /// <para><paramref name="mtime"/> and <paramref name="contentType"/> are the new node's metadata; leaving
    /// them null inherits the stored content's, which makes a later mtime comparison (<c>psps sync</c>) see a
    /// difference and re-hash the file.</para></summary>
    public Task<NodeModel> LinkAsync(
        string path,
        string sha256,
        long size,
        bool overwrite,
        DateTimeOffset? mtime,
        string? contentType,
        CancellationToken ct) =>
        SendJsonAsync<NodeModel>(
            HttpMethod.Post,
            "v1/files/link",
            new { path, sha256, size, overwrite, mtime = mtime?.ToString("O", CultureInfo.InvariantCulture), contentType },
            ct);

    /// <summary>mkdir -p (idempotent): <c>Created</c> is false when the folder already existed.</summary>
    public async Task<(NodeModel Node, bool Created)> MkdirAsync(string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/folders")
        {
            Content = JsonContent.Create(new { path }, options: ClientJson.Options),
        };

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        var node = await ReadJsonAsync<NodeModel>(response, ct).ConfigureAwait(false);
        return (node, response.StatusCode == HttpStatusCode.Created);
    }

    /// <summary>Deletes a file or a folder. A recursive folder delete over a subtree that holds files is a JOB
    /// (FS §3.3) and comes back as <c>202</c> with <c>Job</c> set; everything else is <c>204</c>, whose result
    /// carries neither a node nor a job.</summary>
    public async Task<NodeOrJobModel> DeleteAsync(string path, bool recursive, bool permanent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);

        var uri = $"v1/files?path={Uri.EscapeDataString(path)}&recursive={(recursive ? "true" : "false")}&permanent={(permanent ? "true" : "false")}";
        using var response = await http.DeleteAsync(uri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        return response.StatusCode == HttpStatusCode.Accepted
            ? new NodeOrJobModel(null, await ReadJsonAsync<JobModel>(response, ct).ConfigureAwait(false))
            : new NodeOrJobModel(null, null);
    }

    public Task<IReadOnlyList<PartitionModel>> ListPartitionsAsync(CancellationToken ct) =>
        SendJsonAsync<IReadOnlyList<PartitionModel>>(HttpMethod.Get, "v1/partitions", null, ct);

    public Task<PartitionModel> GetPartitionAsync(string idOrName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(idOrName);
        return SendJsonAsync<PartitionModel>(HttpMethod.Get, $"v1/partitions/{Uri.EscapeDataString(idOrName)}", null, ct);
    }

    public Task<PartitionModel> AddPartitionAsync(PartitionCreateModel create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);
        return SendJsonAsync<PartitionModel>(HttpMethod.Post, "v1/partitions", create, ct);
    }

    /// <summary><c>POST /v1/partitions/oauth/start</c> (FS §13, DS §7.3): the consent URL to open and the
    /// state its callback must echo. <paramref name="clientId"/>/<paramref name="clientSecret"/> are
    /// optional — omit them and the server uses its own <c>providers.&lt;kind&gt;.*</c> settings. The secret
    /// never comes back out: the SERVER exchanges the code (ADR-0020). <paramref name="tenant"/> is
    /// OneDrive-only — the Entra ID authority a single-tenant or personal-only registration needs — and has
    /// to be named here, before a partition exists, because the consent URL is built from it.</summary>
    public Task<OAuthStartModel> BeginPartitionOAuthAsync(
        string provider,
        string redirectUri,
        string? clientId,
        string? clientSecret,
        string? tenant,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(provider);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);

        var body = new OAuthStartBody(provider, redirectUri, clientId, clientSecret, tenant);
        return SendJsonAsync<OAuthStartModel>(HttpMethod.Post, "v1/partitions/oauth/start", body, ct);
    }

    /// <summary><c>POST /v1/partitions</c> carrying the <c>oauth</c> block: the same create body as
    /// <see cref="AddPartitionAsync"/> plus the state and the authorisation code the provider redirected
    /// back with (FS §4.2).</summary>
    public Task<PartitionModel> AddPartitionWithOAuthAsync(PartitionCreateModel create, string state, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentException.ThrowIfNullOrEmpty(state);
        ArgumentException.ThrowIfNullOrEmpty(code);

        var body = new PartitionCreateWithOAuthBody(
            create.Name,
            create.Provider,
            create.Root,
            create.Config,
            create.Tags,
            create.Priority,
            new OAuthCallbackBody(state, code));

        return SendJsonAsync<PartitionModel>(HttpMethod.Post, "v1/partitions", body, ct);
    }

    /// <summary><c>POST /v1/partitions/{id}/reauth</c> (FS §4.3): a fresh consent URL for a partition whose
    /// grant has lapsed, built with the OAuth client its own config names.</summary>
    public Task<OAuthStartModel> BeginReauthAsync(string idOrName, string redirectUri, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(idOrName);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);

        return SendJsonAsync<OAuthStartModel>(
            HttpMethod.Post,
            $"v1/partitions/{Uri.EscapeDataString(idOrName)}/reauth",
            new ReauthStartBody(redirectUri),
            ct);
    }

    /// <summary><c>POST /v1/partitions/{id}/reauth/complete</c>: hands the code back, and gets the partition
    /// as it stands after the token has been replaced and a health check re-run.</summary>
    public Task<PartitionModel> CompleteReauthAsync(string idOrName, string state, string code, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(idOrName);
        ArgumentException.ThrowIfNullOrEmpty(state);
        ArgumentException.ThrowIfNullOrEmpty(code);

        return SendJsonAsync<PartitionModel>(
            HttpMethod.Post,
            $"v1/partitions/{Uri.EscapeDataString(idOrName)}/reauth/complete",
            new OAuthCallbackBody(state, code),
            ct);
    }

    // The OAuth request bodies are private: they exist only to put the right JSON on the wire, and every one
    // of their shapes is already public as a method parameter.
    private sealed record OAuthStartBody(string Provider, string RedirectUri, string? ClientId, string? ClientSecret, string? Tenant = null);

    private sealed record ReauthStartBody(string RedirectUri);

    private sealed record OAuthCallbackBody(string State, string Code);

    private sealed record PartitionCreateWithOAuthBody(
        string Name,
        string Provider,
        string? Root,
        JsonObject Config,
        IReadOnlyList<string>? Tags,
        int? Priority,
        OAuthCallbackBody OAuth);

    /// <summary><c>PATCH /v1/partitions/{id}</c>. The body is assembled by hand so an omitted field is
    /// genuinely absent from the JSON — the server distinguishes "leave alone" from "set to null" by
    /// property presence (FS §4.1).</summary>
    public Task<PartitionModel> PatchPartitionAsync(string idOrName, PartitionPatchModel patch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(idOrName);
        ArgumentNullException.ThrowIfNull(patch);

        var body = new JsonObject();
        if (patch.Name is { } name)
        {
            body["name"] = name;
        }

        if (patch.State is { } state)
        {
            body["state"] = state;
        }

        if (patch.Priority is { } priority)
        {
            body["priority"] = priority;
        }

        if (patch.Tags is { } tags)
        {
            body["tags"] = new JsonArray([.. tags.Select(t => (JsonNode?)JsonValue.Create(t))]);
        }

        if (patch.HeadroomBytes is { } headroomBytes)
        {
            body["headroomBytes"] = headroomBytes;
        }

        if (patch.HeadroomPercent is { } headroomPercent)
        {
            body["headroomPercent"] = headroomPercent;
        }

        if (patch.CapacityOverrideBytes.HasValue)
        {
            body["capacityOverrideBytes"] = patch.CapacityOverrideBytes.Value is { } capacity ? JsonValue.Create(capacity) : null;
        }

        return SendJsonAsync<PartitionModel>(HttpMethod.Patch, $"v1/partitions/{Uri.EscapeDataString(idOrName)}", body, ct);
    }

    /// <summary><c>PATCH /v1/partitions/{id}</c> with <c>state: draining</c> (FS §4.2, §9): the partition as
    /// stored, plus the id of the <c>drain</c> job the server started for it, which it reports in the
    /// <c>X-Psps-Job</c> header. The caller follows that job with <see cref="WaitForJobAsync"/> or
    /// <see cref="WatchJobAsync"/>.
    ///
    /// <para><c>JobId</c> is null only for a server that answered without the header — an older build. It is
    /// never inferred from the job list: by the time this returns, the active drain need not be the one this
    /// request started.</para></summary>
    public async Task<(PartitionModel Partition, string? JobId)> DrainPartitionAsync(string idOrName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(idOrName);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"v1/partitions/{Uri.EscapeDataString(idOrName)}")
        {
            Content = JsonContent.Create(new JsonObject { ["state"] = "draining" }, options: ClientJson.Options),
        };

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        var partition = await ReadJsonAsync<PartitionModel>(response, ct).ConfigureAwait(false);
        return (partition, GetHeader(response.Headers, "X-Psps-Job"));
    }

    /// <summary><c>POST /v1/partitions/{id}/rescan</c> (FS §4.4, §11, admin): reconciles the partition's
    /// provider tree with the index and hands back the job to follow with <see cref="WaitForJobAsync"/> or
    /// <see cref="WatchJobAsync"/>. The job's <c>result</c> carries the counts.</summary>
    public Task<JobModel> RescanPartitionAsync(string idOrName, bool adoptMissingAsDeleted, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(idOrName);

        return SendJsonAsync<JobModel>(
            HttpMethod.Post,
            $"v1/partitions/{Uri.EscapeDataString(idOrName)}/rescan",
            new { adoptMissingAsDeleted },
            ct);
    }

    /// <summary><c>POST /v1/partitions/{id}/health</c>: runs a health check now (FS §4.3). A partition that
    /// failed its check comes back with <c>health.ok == false</c>; this does not throw for that.</summary>
    public Task<PartitionModel> CheckPartitionHealthAsync(string idOrName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(idOrName);
        return SendJsonAsync<PartitionModel>(HttpMethod.Post, $"v1/partitions/{Uri.EscapeDataString(idOrName)}/health", null, ct);
    }

    public Task<IReadOnlyDictionary<string, ConfigEntryModel>> GetConfigAsync(CancellationToken ct) =>
        SendJsonAsync<IReadOnlyDictionary<string, ConfigEntryModel>>(HttpMethod.Get, "v1/config", null, ct);

    /// <summary><c>PATCH /v1/config</c> (FS §18). A null value removes the stored override so the key falls
    /// back to the file/environment/default value.</summary>
    public Task<IReadOnlyDictionary<string, ConfigEntryModel>> PatchConfigAsync(
        IReadOnlyDictionary<string, JsonNode?> values,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);

        var body = new JsonObject();
        foreach (var (key, value) in values)
        {
            body[key] = value?.DeepClone();
        }

        return SendJsonAsync<IReadOnlyDictionary<string, ConfigEntryModel>>(HttpMethod.Patch, "v1/config", body, ct);
    }

    public async Task RemovePartitionAsync(string idOrName, bool force, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(idOrName);

        var uri = $"v1/partitions/{Uri.EscapeDataString(idOrName)}?force={(force ? "true" : "false")}";
        using var response = await http.DeleteAsync(uri, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<ApiKeyModel>> ListKeysAsync(CancellationToken ct) =>
        SendJsonAsync<IReadOnlyList<ApiKeyModel>>(HttpMethod.Get, "v1/auth/keys", null, ct);

    public async Task<CreatedKeyModel> CreateKeyAsync(string name, string scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(scope);

        var wire = await SendJsonAsync<ApiKeyWireModel>(HttpMethod.Post, "v1/auth/keys", new { name, scope }, ct).ConfigureAwait(false);
        return new CreatedKeyModel(wire.ToModel(), wire.Token ?? throw new PspsApiException(HttpStatusCode.OK, "Internal", "create-key response had no token", null, null));
    }

    public async Task RevokeKeyAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);

        using var response = await http.DeleteAsync($"v1/auth/keys/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<S3CredentialModel>> ListS3CredentialsAsync(CancellationToken ct) =>
        SendJsonAsync<IReadOnlyList<S3CredentialModel>>(HttpMethod.Get, "v1/auth/s3", null, ct);

    public async Task<CreatedS3CredentialModel> CreateS3CredentialAsync(string name, string scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(scope);

        var wire = await SendJsonAsync<S3CredentialWireModel>(HttpMethod.Post, "v1/auth/s3", new { name, scope }, ct).ConfigureAwait(false);
        return new CreatedS3CredentialModel(
            wire.ToModel(),
            wire.SecretAccessKey ?? throw new PspsApiException(HttpStatusCode.OK, "Internal", "create-s3-credential response had no secret", null, null));
    }

    public async Task RevokeS3CredentialAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);

        using var response = await http.DeleteAsync($"v1/auth/s3/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }
    }

    public Task<RuleSetModel> GetRulesAsync(CancellationToken ct) =>
        SendJsonAsync<RuleSetModel>(HttpMethod.Get, "v1/rules", null, ct);

    public Task<RuleSetModel> PutRulesAsync(RuleSetModel rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return SendJsonAsync<RuleSetModel>(HttpMethod.Put, "v1/rules", rules, ct);
    }

    public Task<EvaluateModel> EvaluateAsync(string path, long? size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);

        var uri = $"v1/rules/evaluate?path={Uri.EscapeDataString(path)}";
        if (size is not null)
        {
            uri += $"&size={size.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        return SendJsonAsync<EvaluateModel>(HttpMethod.Get, uri, null, ct);
    }

    // ---- Trash (FS §7) ----

    public Task<PageModel<TrashEntryModel>> ListTrashAsync(string? cursor, int? limit, string? pathPrefix, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(cursor))
        {
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        if (limit is not null)
        {
            query.Add($"limit={limit.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrEmpty(pathPrefix))
        {
            query.Add($"pathPrefix={Uri.EscapeDataString(pathPrefix)}");
        }

        var uri = query.Count == 0 ? "v1/trash" : "v1/trash?" + string.Join('&', query);
        return SendJsonAsync<PageModel<TrashEntryModel>>(HttpMethod.Get, uri, null, ct);
    }

    /// <summary>Puts a trash entry back at <paramref name="toPath"/>, or at its own original path when that
    /// is null. A live file in the way is a <c>409 Conflict</c> unless <paramref name="overwrite"/> is set,
    /// in which case it is trashed in turn.</summary>
    public Task<NodeModel> RestoreAsync(string id, string? toPath, bool overwrite, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);

        return SendJsonAsync<NodeModel>(
            HttpMethod.Post,
            $"v1/trash/{Uri.EscapeDataString(id)}/restore",
            new { toPath, overwrite },
            ct);
    }

    public async Task PurgeTrashEntryAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);

        using var response = await http.DeleteAsync($"v1/trash/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Bulk purge of everything trashed longer ago than <paramref name="olderThan"/>, an ISO-8601
    /// duration (<c>P30D</c>, <c>PT1H</c>, <c>PT0S</c> for everything). Returns how many entries went.</summary>
    public async Task<int> PurgeTrashAsync(string olderThan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(olderThan);

        var result = await SendJsonAsync<PurgeResultModel>(HttpMethod.Post, "v1/trash/purge", new { olderThan }, ct).ConfigureAwait(false);
        return result.Purged;
    }

    // ---- Shares (FS §10) ----

    /// <summary><c>POST /v1/shares</c>: exactly one of <paramref name="expiresIn"/> and
    /// <paramref name="expiresAt"/> must be given — the server answers 400 <c>Validation</c> otherwise.
    /// <see cref="CreatedShareModel.Url"/> carries the only copy of the share token this call, or anything
    /// else, will ever hand back (FS §10).</summary>
    public Task<CreatedShareModel> CreateShareAsync(
        string path,
        TimeSpan? expiresIn,
        DateTimeOffset? expiresAt,
        int? maxDownloads,
        string? password,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var body = new
        {
            path,
            expiresIn = expiresIn is { } duration ? XmlConvert.ToString(duration) : null,
            expiresAt = expiresAt?.ToString("O", CultureInfo.InvariantCulture),
            maxDownloads,
            password,
        };

        return SendJsonAsync<CreatedShareModel>(HttpMethod.Post, "v1/shares", body, ct);
    }

    /// <summary><c>GET /v1/shares?cursor=&amp;limit=</c>, newest first (FS §10). Never carries a token or a
    /// url — the server does not return them here.</summary>
    public Task<PageModel<ShareModel>> ListSharesAsync(string? cursor, int? limit, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(cursor))
        {
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        if (limit is not null)
        {
            query.Add($"limit={limit.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        var uri = query.Count == 0 ? "v1/shares" : "v1/shares?" + string.Join('&', query);
        return SendJsonAsync<PageModel<ShareModel>>(HttpMethod.Get, uri, null, ct);
    }

    /// <summary><c>DELETE /v1/shares/{id}</c> (FS §10): idempotent — revoking an already-revoked share returns
    /// it unchanged rather than failing. An unknown id is <c>PspsApiException</c> with code <c>NotFound</c>.</summary>
    public Task<ShareModel> RevokeShareAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return SendJsonAsync<ShareModel>(HttpMethod.Delete, $"v1/shares/{Uri.EscapeDataString(id)}", null, ct);
    }

    // ---- Jobs (FS §16) ----

    public Task<PageModel<JobModel>> ListJobsAsync(string? status, string? kind, string? cursor, int? limit, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(status))
        {
            query.Add($"status={Uri.EscapeDataString(status)}");
        }

        if (!string.IsNullOrEmpty(kind))
        {
            query.Add($"kind={Uri.EscapeDataString(kind)}");
        }

        if (!string.IsNullOrEmpty(cursor))
        {
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        if (limit is not null)
        {
            query.Add($"limit={limit.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        var uri = query.Count == 0 ? "v1/jobs" : "v1/jobs?" + string.Join('&', query);
        return SendJsonAsync<PageModel<JobModel>>(HttpMethod.Get, uri, null, ct);
    }

    /// <summary><c>POST /v1/rebalance/plan</c> (FS §9, admin): what a rebalance WOULD move. Nothing travels
    /// until <see cref="ApplyRebalanceAsync"/>; with <paramref name="dryRun"/> the plan is not even stored, so
    /// it comes back without an id.</summary>
    public Task<RebalancePlanModel> PlanRebalanceAsync(string mode, bool dryRun, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);
        return SendJsonAsync<RebalancePlanModel>(HttpMethod.Post, "v1/rebalance/plan", new { mode, dryRun }, ct);
    }

    /// <summary><c>GET /v1/rebalance/plans/{id}</c> (FS §9, admin). A plan that has expired (1 h) is a 404.</summary>
    public Task<RebalancePlanModel> GetRebalancePlanAsync(string planId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(planId);
        return SendJsonAsync<RebalancePlanModel>(HttpMethod.Get, $"v1/rebalance/plans/{Uri.EscapeDataString(planId)}", null, ct);
    }

    /// <summary><c>POST /v1/rebalance/apply</c> (FS §9, admin): turns the plan into the job that executes it,
    /// which the caller follows with <see cref="WaitForJobAsync"/> or <see cref="WatchJobAsync"/>.</summary>
    public Task<JobModel> ApplyRebalanceAsync(string planId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(planId);
        return SendJsonAsync<JobModel>(HttpMethod.Post, "v1/rebalance/apply", new { planId }, ct);
    }

    /// <summary><c>POST /v1/integrity/scrub</c> (FS §8.2, §13, admin): starts the sweep and hands back the
    /// job to follow with <see cref="WaitForJobAsync"/> or <see cref="WatchJobAsync"/>.</summary>
    public Task<JobModel> ScrubAsync(string level, string? partition, double? samplePercent, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(level);
        return SendJsonAsync<JobModel>(HttpMethod.Post, "v1/integrity/scrub", new { level, partition, samplePercent }, ct);
    }

    /// <summary><c>POST /v1/index/snapshot</c> (FS §11, §13, admin): starts a snapshot of the index and hands
    /// back the job to follow with <see cref="WaitForJobAsync"/> or <see cref="WatchJobAsync"/>. The job's
    /// <c>result</c> carries the name the copy was written under.</summary>
    public Task<JobModel> SnapshotIndexAsync(CancellationToken ct) =>
        SendJsonAsync<JobModel>(HttpMethod.Post, "v1/index/snapshot", null, ct);

    /// <summary><c>GET /v1/index/snapshots</c> (FS §11, §13, admin): every copy of the index the server knows
    /// it has left on a partition, newest first.</summary>
    public Task<IReadOnlyList<IndexSnapshotModel>> ListIndexSnapshotsAsync(CancellationToken ct) =>
        SendJsonAsync<IReadOnlyList<IndexSnapshotModel>>(HttpMethod.Get, "v1/index/snapshots", null, ct);

    /// <summary><c>GET /v1/integrity/issues</c> (FS §13, admin): the blobs whose last verification was not
    /// <c>ok</c>, keyset-paged.</summary>
    public Task<PageModel<IntegrityIssueModel>> ListIntegrityIssuesAsync(
        string? partition,
        string? cursor,
        int? limit,
        CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(partition))
        {
            query.Add($"partition={Uri.EscapeDataString(partition)}");
        }

        if (!string.IsNullOrEmpty(cursor))
        {
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        }

        if (limit is not null)
        {
            query.Add($"limit={limit.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        var uri = query.Count == 0 ? "v1/integrity/issues" : "v1/integrity/issues?" + string.Join('&', query);
        return SendJsonAsync<PageModel<IntegrityIssueModel>>(HttpMethod.Get, uri, null, ct);
    }

    public Task<JobModel> GetJobAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SendJsonAsync<JobModel>(HttpMethod.Get, $"v1/jobs/{Uri.EscapeDataString(id)}", null, ct);
    }

    public Task<JobModel> CancelJobAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SendJsonAsync<JobModel>(HttpMethod.Post, $"v1/jobs/{Uri.EscapeDataString(id)}/cancel", null, ct);
    }

    /// <summary>Puts a failed or cancelled job back in the queue, resuming from its checkpoint (FS §16).</summary>
    public Task<JobModel> RequeueJobAsync(string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        return SendJsonAsync<JobModel>(HttpMethod.Post, $"v1/jobs/{Uri.EscapeDataString(id)}/requeue", null, ct);
    }

    /// <summary>Polls until the job finishes and returns it; a <c>failed</c> or <c>cancelled</c> job throws
    /// <see cref="JobFailedException"/>, so a caller that only wants the happy path does not have to inspect
    /// the status itself.</summary>
    public async Task<JobModel> WaitForJobAsync(string id, TimeSpan pollInterval, CancellationToken ct)
    {
        var job = await WatchJobAsync(id, pollInterval, null, ct).ConfigureAwait(false);
        return job.Status == "succeeded" ? job : throw new JobFailedException(job);
    }

    /// <summary>Polls until the job finishes, handing every poll to <paramref name="onPoll"/> on the way, and
    /// returns the terminal job WHATEVER its status — what <c>psps jobs watch</c> needs, which has to print
    /// progress as it goes and map the outcome to an exit code rather than to an exception.</summary>
    public async Task<JobModel> WatchJobAsync(string id, TimeSpan pollInterval, Action<JobModel>? onPoll, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);

        while (true)
        {
            var job = await GetJobAsync(id, ct).ConfigureAwait(false);
            onPoll?.Invoke(job);

            if (job.IsTerminal)
            {
                return job;
            }

            await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One request whose answer is either a node (<c>200</c>) or a job (<c>202</c>) — the shape every
    /// folder-capable operation has since M6.</summary>
    private async Task<NodeOrJobModel> SendNodeOrJobAsync(string uri, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(body, options: ClientJson.Options),
        };

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        return response.StatusCode == HttpStatusCode.Accepted
            ? new NodeOrJobModel(null, await ReadJsonAsync<JobModel>(response, ct).ConfigureAwait(false))
            : new NodeOrJobModel(await ReadJsonAsync<NodeModel>(response, ct).ConfigureAwait(false), null);
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string uri, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: ClientJson.Options);
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowApiExceptionAsync(response, ct).ConfigureAwait(false);
        }

        return await ReadJsonAsync<T>(response, ct).ConfigureAwait(false);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var result = await response.Content.ReadFromJsonAsync<T>(ClientJson.Options, ct).ConfigureAwait(false);
        return result ?? throw new PspsApiException(response.StatusCode, "Internal", "empty response body", null, null);
    }

    /// <summary>Parses the FS §15 error envelope and throws <see cref="PspsApiException"/>; never returns.
    /// When the body is not a valid envelope, falls back to <c>"Http&lt;status&gt;"</c> with the raw body (or
    /// reason phrase) as the message.</summary>
    private static async Task ThrowApiExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        ErrorEnvelope? envelope = null;
        try
        {
            envelope = JsonSerializer.Deserialize<ErrorEnvelope>(body, ClientJson.Options);
        }
        catch (JsonException)
        {
            // Not a JSON envelope (proxy error page, empty body, ...) — fall through to the generic case below.
        }

        if (envelope?.Error is { } error)
        {
            throw new PspsApiException(response.StatusCode, error.Code, error.Message, error.Details, error.RequestId);
        }

        var code = $"Http{(int)response.StatusCode}";
        var message = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase ?? code : body;
        throw new PspsApiException(response.StatusCode, code, message, null, null);
    }

    private static string? GetHeader(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static string ContentUri(string path) => $"v1/files/content?path={Uri.EscapeDataString(path)}";

    private static string StatUri(string path) => $"v1/files/stat?path={Uri.EscapeDataString(path)}";

    private static string PartUri(string uploadId, int partNumber) =>
        $"v1/uploads/{Uri.EscapeDataString(uploadId)}/parts/{partNumber.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>Wraps an <see cref="HttpContent"/> stream so disposing it also disposes the owning
/// <see cref="HttpResponseMessage"/> — the caller of <see cref="PspsClient.DownloadAsync"/> only ever sees one
/// disposable (<c>DownloadResponse.Content</c>).</summary>
internal sealed class ResponseOwnedStream(Stream inner, HttpResponseMessage response) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => inner.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        response.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
