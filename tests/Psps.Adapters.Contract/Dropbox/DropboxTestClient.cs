using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Time;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Builds the Dropbox adapter over a <see cref="ScriptedHandler"/>, and names the credentials it is
/// built with. Every one of them is a canary: the adapter is never supposed to put an app secret, a refresh
/// token or an access token into a message, a log line or an exception, and a test that plants a
/// recognisable value can assert that rather than hope.</summary>
internal static class DropboxTestClient
{
    public const string AppKey = "canaryappkey123";
    public const string AppSecret = "CANARY-app-secret-9qQz";
    public const string RefreshToken = "CANARY-refresh-token-dbx-77";

    /// <summary>Shaped like a real Dropbox short-lived token (<c>sl.</c> prefix), so the scrubber's own
    /// marker for one is exercised as well as the canary text.</summary>
    public const string AccessToken = "sl.CANARYaccessTOKENdropbox0123456789";

    public const string RootName = "ps-ps";

    /// <summary>The RPC host every metadata call goes to.</summary>
    public const string RpcHost = "api.dropboxapi.com";

    /// <summary>The content host uploads and downloads go to.</summary>
    public const string ContentHost = "content.dropboxapi.com";

    /// <summary>Polly validates <c>BreakDuration</c> against a 500 ms floor; see the OneDrive twin.</summary>
    public static readonly TimeSpan MinBreakDuration = TimeSpan.FromMilliseconds(500);

    public static readonly TimeSpan LongBreakDuration = TimeSpan.FromSeconds(30);

    /// <summary>One attempt, no backoff, a breaker that cannot trip inside a single test: whatever is under
    /// test is not the pipeline.</summary>
    public static readonly DropboxResilienceOptions NoResilience = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 1000,
        BreakDuration: MinBreakDuration);

    public static DropboxConfig Config() => new(AppKey, AppSecret, RefreshToken, "someone@example.com");

    public static DropboxClient Client(
        ScriptedHandler handler,
        TimeSpan? attemptTimeout = null,
        TimeSpan? completeAttemptTimeout = null,
        TimeProvider? timeProvider = null,
        TimeSpan? responseWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new DropboxClient(
            Config(),
            new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            new SystemClock(),
            attemptTimeout,
            completeAttemptTimeout,
            onRotatedRefreshToken: null,
            timeProvider,
            responseWaitTimeout);
    }

    /// <summary><paramref name="timeProvider"/> goes to the PIPELINE (backoff, the breaker) and the
    /// adapter's own finish-lookup delay — what the existing resilience suite already fakes. It is
    /// deliberately NOT handed to the client's own attempt timeout and response-wait timer as well:
    /// <see cref="RecordingTimeProvider"/> grants every wait it is asked for immediately, which is right for
    /// a backoff delay a test does not want to sit through, but would make the client's OWN timers fire
    /// instantly too and cut off a call a resilience test expects to succeed. A test of the client's timers
    /// passes <paramref name="clientTimeProvider"/> instead, and everything else stays on the wall
    /// clock.</summary>
    public static DropboxAdapter Adapter(
        ScriptedHandler handler,
        DropboxResilienceOptions? resilience = null,
        DropboxLimits? limits = null,
        TimeProvider? timeProvider = null,
        string root = RootName,
        TimeProvider? clientTimeProvider = null) =>
        new(
            Client(
                handler,
                (resilience ?? NoResilience).EffectiveAttemptTimeout,
                (resilience ?? NoResilience).EffectiveCompleteAttemptTimeout,
                clientTimeProvider,
                (resilience ?? NoResilience).EffectiveResponseWaitTimeout),
            root,
            limits ?? DropboxLimits.Default,
            resilience ?? NoResilience,
            NullLogger.Instance,
            timeProvider);

    public static DropboxPipeline Pipeline(DropboxResilienceOptions? resilience = null, TimeProvider? timeProvider = null) =>
        new(resilience ?? NoResilience, timeProvider);

    public static DropboxAdapterFactory Factory(ScriptedHandler handler, string? serverAppKey = null)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var options = new PspsOptions();
        options.Providers.Dropbox.AppKey = serverAppKey;

        var settings = Substitute.For<IPspsSettings>();
        settings.Current.Returns(options);

        return new DropboxAdapterFactory(settings, NullLoggerFactory.Instance, new ScriptedClientFactory(handler));
    }

    public static PartitionConfig Partition(string root = RootName) =>
        new("p_dropbox", "dbx", root, new JsonObject { ["appKey"] = AppKey, ["refreshToken"] = RefreshToken });

    // ---- scripting helpers -------------------------------------------------

    /// <summary>Answers Dropbox's token endpoint. The access token is minted on first use, so every scripted
    /// test needs this unless it is testing what happens when the refresh fails.</summary>
    public static ScriptedHandler WithToken(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.Always(
            IsToken,
            _ => Scripted.Json($"{{\"access_token\":{Scripted.Quote(AccessToken)},\"token_type\":\"bearer\",\"expires_in\":14400}}"));
    }

    // ---- request matchers --------------------------------------------------

    public static bool IsToken(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.Host == RpcHost
            && uri.AbsolutePath == "/oauth2/token";
    }

    /// <summary>An RPC call — <c>POST https://api.dropboxapi.com/2/&lt;endpoint&gt;</c>.</summary>
    public static Func<HttpRequestMessage, bool> IsRpc(string endpoint) =>
        request => request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.Host == RpcHost
            && uri.AbsolutePath == "/2/" + endpoint;

    /// <summary>An RPC call whose JSON argument has <paramref name="field"/> equal to
    /// <paramref name="value"/> — how a test tells <c>get_metadata</c> of one path from another.</summary>
    public static Func<HttpRequestMessage, bool> IsRpc(string endpoint, string field, string value) =>
        request => IsRpc(endpoint)(request) && ArgOf(request, field) == value;

    /// <summary>A content-host call — uploads and downloads.</summary>
    public static Func<HttpRequestMessage, bool> IsContent(string endpoint) =>
        request => request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.Host == ContentHost
            && uri.AbsolutePath == "/2/" + endpoint;

    public static Func<RecordedRequest, bool> WasRpc(string endpoint) =>
        request => request.Method == HttpMethod.Post && request.Uri.Host == RpcHost && request.Path == "/2/" + endpoint;

    public static Func<RecordedRequest, bool> WasContent(string endpoint) =>
        request => request.Method == HttpMethod.Post && request.Uri.Host == ContentHost && request.Path == "/2/" + endpoint;

    /// <summary>Every request to Dropbox's API proper — RPC or content, never the token endpoint.</summary>
    public static IReadOnlyList<RecordedRequest> ApiRequests(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.RequestsMatching(r => r.Path.StartsWith("/2/", StringComparison.Ordinal));
    }

    public static IReadOnlyList<RecordedRequest> TokenRequests(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.RequestsMatching(r => r.Path == "/oauth2/token");
    }

    /// <summary>One string field of an RPC request's JSON body, read from the live request (before it is
    /// sent, so the content is buffered first).</summary>
    public static string? ArgOf(HttpRequestMessage request, string field)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Content is null)
        {
            return null;
        }

        var text = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(field, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The JSON argument a recorded RPC request carried in its body.</summary>
    public static JsonElement Body(this RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonDocument.Parse(request.Body).RootElement.Clone();
    }

    /// <summary>The JSON argument a recorded content-host request carried in <c>Dropbox-API-Arg</c>.</summary>
    public static JsonElement Arg(this RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var header = request.Header("Dropbox-API-Arg") ?? throw new InvalidOperationException("no Dropbox-API-Arg header");
        return JsonDocument.Parse(header).RootElement.Clone();
    }

    // ---- response builders -------------------------------------------------

    /// <summary>One file's metadata, with the fields the adapter reads.</summary>
    public static string FileJson(
        string id,
        string name,
        long size,
        string? pathDisplay = null,
        DateTimeOffset? clientModified = null,
        DateTimeOffset? serverModified = null,
        string? contentHash = null,
        string rev = "015f1a2b3c4d")
    {
        var display = pathDisplay ?? "/" + RootName + "/" + name;
        var json = new StringBuilder("{\".tag\":\"file\"")
            .Append(",\"id\":").Append(Scripted.Quote(id))
            .Append(",\"name\":").Append(Scripted.Quote(name))
            .Append(",\"path_display\":").Append(Scripted.Quote(display))
            .Append(",\"path_lower\":").Append(Scripted.Quote(display.ToLowerInvariant()))
            .Append(",\"size\":").Append(size.ToString(CultureInfo.InvariantCulture))
            .Append(",\"rev\":").Append(Scripted.Quote(rev));

        if (clientModified is { } client)
        {
            json.Append(",\"client_modified\":").Append(Scripted.Quote(Timestamp(client)));
        }

        if (serverModified is { } server)
        {
            json.Append(",\"server_modified\":").Append(Scripted.Quote(Timestamp(server)));
        }

        if (contentHash is not null)
        {
            json.Append(",\"content_hash\":").Append(Scripted.Quote(contentHash));
        }

        return json.Append('}').ToString();
    }

    public static string FolderJson(string id, string name, string? pathDisplay = null)
    {
        var display = pathDisplay ?? "/" + RootName + "/" + name;
        return "{\".tag\":\"folder\",\"id\":" + Scripted.Quote(id)
            + ",\"name\":" + Scripted.Quote(name)
            + ",\"path_display\":" + Scripted.Quote(display)
            + ",\"path_lower\":" + Scripted.Quote(display.ToLowerInvariant()) + "}";
    }

    /// <summary>A <c>list_folder</c> or <c>list_folder/continue</c> page.</summary>
    public static string ListJson(IEnumerable<string> entries, string cursor = "cursor-1", bool hasMore = false) =>
        "{\"entries\":[" + string.Join(",", entries) + "],\"cursor\":" + Scripted.Quote(cursor)
        + ",\"has_more\":" + (hasMore ? "true" : "false") + "}";

    /// <summary>The <c>{"metadata": …}</c> wrapper <c>move_v2</c>, <c>copy_v2</c>, <c>delete_v2</c> and
    /// <c>create_folder_v2</c> answer with.</summary>
    public static string Wrapped(string metadata) => "{\"metadata\":" + metadata + "}";

    /// <summary>Dropbox's own error envelope: an <c>error_summary</c> made of the tags joined by <c>/</c> and
    /// ending with Dropbox's trailing dots, plus the structured <c>error</c>.</summary>
    public static HttpResponseMessage DropboxError(
        HttpStatusCode status,
        string summary,
        string? errorJson = null,
        int? retryAfterSeconds = null)
    {
        var body = "{\"error_summary\":" + Scripted.Quote(summary + "/..") + ",\"error\":" + (errorJson ?? "{}") + "}";
        var response = Scripted.Json(body, status);
        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString(CultureInfo.InvariantCulture));
        }

        return response;
    }

    /// <summary>A 409 endpoint error.</summary>
    public static HttpResponseMessage Conflict(string summary) => DropboxError(HttpStatusCode.Conflict, summary);

    public static HttpResponseMessage SpaceUsage(long used, long allocated, string tag = "individual") =>
        Scripted.Json(
            "{\"used\":" + used.ToString(CultureInfo.InvariantCulture)
            + ",\"allocation\":{\".tag\":" + Scripted.Quote(tag)
            + ",\"allocated\":" + allocated.ToString(CultureInfo.InvariantCulture) + "}}");

    /// <summary>Dropbox's timestamp format: whole seconds, UTC, a literal <c>Z</c>.</summary>
    public static string Timestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Hands every <c>CreateClient</c> the one scripted handler.</summary>
    private sealed class ScriptedClientFactory(ScriptedHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
