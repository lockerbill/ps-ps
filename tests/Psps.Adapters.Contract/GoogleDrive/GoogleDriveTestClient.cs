using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Builds the Drive adapter over a <see cref="ScriptedHandler"/>, and names the credentials it is
/// built with. Every one of them is a canary: the adapter is never supposed to put a client secret, a
/// refresh token or an access token into a message, a log line or an exception, and a test that plants a
/// recognisable value can assert that rather than hope.</summary>
internal static class GoogleDriveTestClient
{
    public const string ClientId = "psps-test.apps.googleusercontent.com";
    public const string ClientSecret = "CANARY-client-secret-2wSx";
    public const string RefreshToken = "CANARY-refresh-token-1//0aBc";
    public const string AccessToken = "CANARY-access-token-ya29.AbC";

    public const string RootName = "ps-ps";

    /// <summary>The id the scripted root lookup answers with — the <c>ps-ps</c> folder itself, not the
    /// folder it lives in.</summary>
    public const string RootFolderId = "fldr-root-psps";

    /// <summary>Polly validates <c>BreakDuration</c> against a 500 ms floor, so that is the shortest a
    /// fast-running resilience test can use. Declared first: static initialisers run in textual order.
    ///
    /// <para>Only for options whose breaker CANNOT trip. A test that actually opens the circuit must use
    /// <see cref="LongBreakDuration"/>: 500 ms is shorter than the gap between opening the circuit and
    /// asserting on it (five awaited assertions, JIT-ing on the first run after a build), so the breaker
    /// half-opens, the next call reaches the provider, and the test fails for reasons that have nothing to do
    /// with the breaker.</para></summary>
    public static readonly TimeSpan MinBreakDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>A break nothing in the suite ever waits out: a test that opens the circuit asserts that it
    /// STAYS open, so the duration only has to outlast the test.</summary>
    public static readonly TimeSpan LongBreakDuration = TimeSpan.FromSeconds(30);

    /// <summary>One attempt, no backoff, a breaker that cannot trip inside a single test: whatever is under
    /// test is not the pipeline.</summary>
    public static readonly GoogleDriveResilienceOptions NoResilience = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 1000,
        BreakDuration: MinBreakDuration);

    /// <summary>A bucket deep enough that the token limiter never gets in the way of a test about something
    /// else.</summary>
    public static readonly GoogleDriveRateLimiterOptions Unlimited =
        new(Burst: 100_000, TokensPerPeriod: 100_000, ReplenishmentPeriod: TimeSpan.FromMilliseconds(100), QueueLimit: 1024);

    public static GoogleDriveConfig Config(string? rootFolderId = null) =>
        new(ClientId, ClientSecret, RefreshToken, rootFolderId, "someone@example.com");

    public static GoogleDriveRateLimiter Limiter(GoogleDriveRateLimiterOptions? options = null) =>
        new(options ?? Unlimited);

    public static GoogleDriveClient Client(ScriptedHandler handler, string? rootFolderId = null) =>
        new(Config(rootFolderId), new ScriptedHttpClientFactory(handler));

    public static GoogleDriveAdapter Adapter(
        ScriptedHandler handler,
        GoogleDriveResilienceOptions? resilience = null,
        GoogleDriveRateLimiter? limiter = null,
        GoogleDriveLimits? limits = null,
        string? baseFolderId = null) =>
        new(
            Client(handler, baseFolderId),
            RootName,
            baseFolderId,
            limits ?? GoogleDriveLimits.Default,
            resilience ?? NoResilience,
            limiter ?? Limiter(),
            NullLogger.Instance);

    public static FolderIdCache Folders(ScriptedHandler handler, string baseFolderId, GoogleDriveResilienceOptions? resilience = null)
    {
        var client = Client(handler);
        var pipeline = new GoogleDrivePipeline(resilience ?? NoResilience, Limiter());
        return new FolderIdCache(client, pipeline, baseFolderId, RootName, NullLogger.Instance);
    }

    // ---- scripting helpers -------------------------------------------------

    /// <summary>Answers the OAuth token endpoint. The credential refreshes on first use, so every scripted
    /// test needs this unless it is testing what happens when the refresh fails.</summary>
    public static ScriptedHandler WithToken(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.Always(
            IsToken,
            _ => Scripted.Json($"{{\"access_token\":{Scripted.Quote(AccessToken)},\"token_type\":\"Bearer\",\"expires_in\":3600}}"));
    }

    /// <summary>Answers the one <c>files.list</c> that resolves the partition's own <c>ps-ps</c> folder.
    /// Every adapter-level test needs it before anything else can be resolved.</summary>
    public static ScriptedHandler WithRoot(this ScriptedHandler handler, string rootFolderId = RootFolderId)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(
            ListNamed(RootName),
            _ => Scripted.Json(FileListJson([FileJson(rootFolderId, RootName, GoogleDriveLimits.FolderMime)])));
    }

    /// <summary>Answers the <c>files.list</c> that looks for a FOLDER called <paramref name="name"/> in
    /// <paramref name="parentId"/> with the folder itself; a test that wants "no such folder" scripts
    /// <see cref="NoFolder"/> instead.</summary>
    public static ScriptedHandler WithFolder(this ScriptedHandler handler, string parentId, string name, string folderId, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(
            ListNamedIn(parentId, name),
            _ => Scripted.Json(FileListJson([FileJson(folderId, name, GoogleDriveLimits.FolderMime)])),
            times);
    }

    public static ScriptedHandler NoFolder(this ScriptedHandler handler, string parentId, string name, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(ListNamedIn(parentId, name), _ => Scripted.Json(FileListJson([])), times);
    }

    // ---- request matchers --------------------------------------------------

    public static bool IsToken(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post && (request.RequestUri?.Host.Contains("oauth2", StringComparison.Ordinal) ?? false);
    }

    public static bool IsList(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get
            && request.RequestUri is { } uri
            && uri.AbsolutePath.EndsWith("/drive/v3/files", StringComparison.Ordinal);
    }

    /// <summary>The Drive query a <c>files.list</c> carried, un-escaped — what the adapter actually asked
    /// for.</summary>
    public static string? ListQuery(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.RequestUri is null ? null : Scripted.QueryValue(request.RequestUri, "q");
    }

    /// <summary>Matches the by-name lookup of one child of one parent, whatever else the query says.</summary>
    public static Func<HttpRequestMessage, bool> ListNamedIn(string parentId, string name) =>
        request => IsList(request)
            && ListQuery(request) is { } query
            && query.StartsWith($"'{parentId}' in parents", StringComparison.Ordinal)
            && query.Contains($"name = '{name}'", StringComparison.Ordinal);

    /// <summary>Matches a by-name lookup in any parent — for the partition root, whose parent id a test
    /// usually does not care about.</summary>
    public static Func<HttpRequestMessage, bool> ListNamed(string name) =>
        request => IsList(request)
            && ListQuery(request) is { } query
            && query.Contains($"name = '{name}'", StringComparison.Ordinal);

    /// <summary>Matches the plain "everything in this folder" listing, which names no child.</summary>
    public static Func<HttpRequestMessage, bool> ListChildrenOf(string parentId) =>
        request => IsList(request)
            && ListQuery(request) is { } query
            && query.StartsWith($"'{parentId}' in parents", StringComparison.Ordinal)
            && !query.Contains("name = ", StringComparison.Ordinal);

    public static bool IsCreate(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.AbsolutePath.EndsWith("/drive/v3/files", StringComparison.Ordinal)
            && !uri.AbsolutePath.Contains("/upload/", StringComparison.Ordinal);
    }

    public static bool IsMultipartUpload(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.AbsolutePath.Contains("/upload/drive/v3/files", StringComparison.Ordinal)
            && uri.Query.Contains("uploadType=multipart", StringComparison.Ordinal);
    }

    /// <summary>The <c>POST …?uploadType=resumable</c> that opens an upload session.</summary>
    public static bool IsResumableInitiate(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.AbsolutePath.Contains("/upload/drive/v3/files", StringComparison.Ordinal)
            && uri.Query.Contains("uploadType=resumable", StringComparison.Ordinal);
    }

    /// <summary>Matches a request of one method against the session URI itself — a chunk PUT, the status
    /// probe, the final PUT, or the abort's DELETE.</summary>
    public static Func<HttpRequestMessage, bool> IsSession(HttpMethod method, string sessionUri)
    {
        ArgumentNullException.ThrowIfNull(method);
        return request => request.Method == method
            && string.Equals(request.RequestUri?.ToString(), sessionUri, StringComparison.Ordinal);
    }

    /// <summary>Answers the resumable <c>initiate</c> with <paramref name="sessionUri"/>.</summary>
    public static ScriptedHandler WithResumableSession(this ScriptedHandler handler, string sessionUri, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(IsResumableInitiate, _ => Scripted.Session(sessionUri), times);
    }

    public static bool IsGet(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get
            && request.RequestUri is { } uri
            && uri.AbsolutePath.Contains("/drive/v3/files/", StringComparison.Ordinal)
            && !uri.Query.Contains("alt=media", StringComparison.Ordinal);
    }

    public static bool IsMedia(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get
            && request.RequestUri is { } uri
            && uri.Query.Contains("alt=media", StringComparison.Ordinal);
    }

    public static bool IsUpdate(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Patch
            && (request.RequestUri?.AbsolutePath.Contains("/drive/v3/files/", StringComparison.Ordinal) ?? false);
    }

    public static bool IsCopy(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && (request.RequestUri?.AbsolutePath.EndsWith("/copy", StringComparison.Ordinal) ?? false);
    }

    public static bool IsDelete(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Delete;
    }

    public static bool IsAbout(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get
            && (request.RequestUri?.AbsolutePath.EndsWith("/drive/v3/about", StringComparison.Ordinal) ?? false);
    }

    // ---- recorded-request matchers ------------------------------------------

    /// <summary>The <see cref="RecordedRequest"/> twins of the matchers above: a script says what to answer,
    /// an assertion says what went out, and the two are asked the same question.</summary>
    public static bool WasList(RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get && request.Path.EndsWith("/drive/v3/files", StringComparison.Ordinal);
    }

    public static bool WasCreate(RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.Path.EndsWith("/drive/v3/files", StringComparison.Ordinal)
            && !request.Path.Contains("/upload/", StringComparison.Ordinal);
    }

    public static bool WasMultipartUpload(RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.Path.Contains("/upload/drive/v3/files", StringComparison.Ordinal)
            && request.Query.Contains("uploadType=multipart", StringComparison.Ordinal);
    }

    public static bool WasDelete(RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Delete;
    }

    public static bool WasResumableInitiate(RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.Path.Contains("/upload/drive/v3/files", StringComparison.Ordinal)
            && request.Query.Contains("uploadType=resumable", StringComparison.Ordinal);
    }

    /// <summary>The <see cref="RecordedRequest"/> twin of <see cref="IsSession"/>.</summary>
    public static Func<RecordedRequest, bool> WasSession(HttpMethod method, string sessionUri)
    {
        ArgumentNullException.ThrowIfNull(method);
        return request => request.Method == method && string.Equals(request.Uri.ToString(), sessionUri, StringComparison.Ordinal);
    }

    // ---- response builders -------------------------------------------------

    /// <summary>One <c>files</c> resource, with only the fields the adapter asks for. <c>size</c> is a JSON
    /// STRING on Drive, which is exactly the sort of thing a hand-rolled parser gets wrong.</summary>
    public static string FileJson(
        string id,
        string name,
        string mimeType = GoogleDriveLimits.DefaultFileMime,
        long? size = null,
        string? md5 = null,
        string? sha256 = null,
        DateTimeOffset? created = null,
        DateTimeOffset? modified = null)
    {
        var json = new StringBuilder("{\"kind\":\"drive#file\",\"id\":").Append(Scripted.Quote(id))
            .Append(",\"name\":").Append(Scripted.Quote(name))
            .Append(",\"mimeType\":").Append(Scripted.Quote(mimeType));

        if (size is { } bytes)
        {
            json.Append(",\"size\":").Append(Scripted.Quote(bytes.ToString(CultureInfo.InvariantCulture)));
        }

        if (md5 is not null)
        {
            json.Append(",\"md5Checksum\":").Append(Scripted.Quote(md5));
        }

        if (sha256 is not null)
        {
            json.Append(",\"sha256Checksum\":").Append(Scripted.Quote(sha256));
        }

        if (created is { } createdAt)
        {
            json.Append(",\"createdTime\":").Append(Scripted.Quote(Rfc3339(createdAt)));
        }

        if (modified is { } modifiedAt)
        {
            json.Append(",\"modifiedTime\":").Append(Scripted.Quote(Rfc3339(modifiedAt)));
        }

        return json.Append('}').ToString();
    }

    public static string FileListJson(IEnumerable<string> files, string? nextPageToken = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        var token = nextPageToken is null ? "" : $"\"nextPageToken\":{Scripted.Quote(nextPageToken)},";
        return $"{{\"kind\":\"drive#fileList\",{token}\"files\":[{string.Join(",", files)}]}}";
    }

    public static string AboutJson(long? limit, long? usage, string? email = null)
    {
        var quota = new StringBuilder("{");
        if (limit is { } capacity)
        {
            quota.Append("\"limit\":").Append(Scripted.Quote(capacity.ToString(CultureInfo.InvariantCulture))).Append(',');
        }

        if (usage is { } used)
        {
            quota.Append("\"usage\":").Append(Scripted.Quote(used.ToString(CultureInfo.InvariantCulture))).Append(',');
        }

        quota.Append("\"usageInDrive\":\"0\"}");

        var user = email is null ? "" : $",\"user\":{{\"emailAddress\":{Scripted.Quote(email)}}}";
        return $"{{\"kind\":\"drive#about\",\"storageQuota\":{quota}{user}}}";
    }

    public static string Rfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Pulls one field out of a recorded JSON request body, so an assertion reads as
    /// "the metadata carried this parents id" rather than a substring hunt.</summary>
    public static JsonElement Json(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
