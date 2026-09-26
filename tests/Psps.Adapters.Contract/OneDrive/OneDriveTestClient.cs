using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Time;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Builds the OneDrive adapter over a <see cref="ScriptedHandler"/>, and names the credentials it
/// is built with. Every one of them is a canary: the adapter is never supposed to put a client secret, a
/// refresh token or an access token into a message, a log line or an exception, and a test that plants a
/// recognisable value can assert that rather than hope.</summary>
internal static class OneDriveTestClient
{
    public const string ClientId = "11111111-2222-3333-4444-555555555555";
    public const string ClientSecret = "CANARY-client-secret-2wSx";
    public const string RefreshToken = "CANARY-refresh-token-M.C123";
    public const string AccessToken = "CANARY-access-token-EwAoA8l6";

    public const string RootName = "ps-ps";

    /// <summary>The Graph host every non-token, non-download request goes to.</summary>
    public const string GraphHost = "graph.microsoft.com";

    /// <summary>Polly validates <c>BreakDuration</c> against a 500 ms floor, so that is the shortest a
    /// fast-running resilience test can use. Only for options whose breaker CANNOT trip — a test that
    /// actually opens the circuit uses <see cref="LongBreakDuration"/>, because 500 ms is shorter than the
    /// gap between opening the circuit and asserting on it.</summary>
    public static readonly TimeSpan MinBreakDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>A break nothing in the suite ever waits out: a test that opens the circuit asserts that it
    /// STAYS open, so the duration only has to outlast the test.</summary>
    public static readonly TimeSpan LongBreakDuration = TimeSpan.FromSeconds(30);

    /// <summary>One attempt, no backoff, a breaker that cannot trip inside a single test: whatever is under
    /// test is not the pipeline.</summary>
    public static readonly OneDriveResilienceOptions NoResilience = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 1,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 1000,
        BreakDuration: MinBreakDuration);

    /// <summary>Poll fast and give up quickly: the asynchronous copy monitor is the one operation with a
    /// wall-clock budget, and a contract test must not spend two minutes proving it runs out.</summary>
    public static readonly OneDriveLimits FastLimits = OneDriveLimits.Default with
    {
        CopyPollInterval = TimeSpan.Zero,
        CopyPollAttempts = 3,
    };

    public static OneDriveConfig Config(string? driveId = null, string? driveType = null) =>
        new(ClientId, ClientSecret, RefreshToken, driveId, driveType, "someone@example.com", "common");

    public static OneDriveClient Client(
        ScriptedHandler handler,
        string? driveId = null,
        string? driveType = null,
        TimeSpan? attemptTimeout = null,
        TimeSpan? completeAttemptTimeout = null,
        TimeProvider? timeProvider = null,
        TimeSpan? responseWaitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new OneDriveClient(
            Config(driveId, driveType),
            new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            new SystemClock(),
            attemptTimeout,
            completeAttemptTimeout,
            onRotatedRefreshToken: null,
            timeProvider,
            responseWaitTimeout);
    }

    /// <summary>The adapter, already told which drive type it is on — the probe
    /// <see cref="OneDriveAdapterFactory"/> runs is a factory concern, and most tests are about something
    /// else.
    ///
    /// <para><paramref name="timeProvider"/> goes to the PIPELINE (backoff, the breaker) and the adapter's
    /// own copy-poll delay — what the existing resilience suite already fakes. It is deliberately NOT handed
    /// to the client's own attempt timeout and response-wait timer as well: <see cref="RecordingTimeProvider"/>
    /// grants every wait it is asked for immediately, which is exactly right for a backoff delay a test does
    /// not want to sit through, but would make the client's OWN timers fire instantly too and cut off a call
    /// a resilience test expects to succeed. A test of the client's timers passes
    /// <paramref name="clientTimeProvider"/> instead, and everything else stays on the wall clock.</para></summary>
    public static OneDriveAdapter Adapter(
        ScriptedHandler handler,
        string driveType = "business",
        OneDriveResilienceOptions? resilience = null,
        OneDriveLimits? limits = null,
        string? driveId = null,
        TimeProvider? timeProvider = null,
        TimeProvider? clientTimeProvider = null) =>
        new(
            Client(
                handler,
                driveId,
                driveType,
                (resilience ?? NoResilience).EffectiveAttemptTimeout,
                (resilience ?? NoResilience).EffectiveCompleteAttemptTimeout,
                clientTimeProvider,
                (resilience ?? NoResilience).EffectiveResponseWaitTimeout),
            RootName,
            driveType,
            limits ?? FastLimits,
            resilience ?? NoResilience,
            NullLogger.Instance,
            timeProvider);

    public static OneDrivePipeline Pipeline(OneDriveResilienceOptions? resilience = null, TimeProvider? timeProvider = null) =>
        new(resilience ?? NoResilience, timeProvider);

    public static OneDriveAdapterFactory Factory(ScriptedHandler handler, string? serverClientId = null)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var options = new PspsOptions();
        options.Providers.Onedrive.ClientId = serverClientId;

        var settings = Substitute.For<IPspsSettings>();
        settings.Current.Returns(options);

        return new OneDriveAdapterFactory(settings, NullLoggerFactory.Instance, new ScriptedClientFactory(handler));
    }

    public static PartitionConfig Partition(string? driveId = null, string? driveType = null, string root = RootName)
    {
        var config = new JsonObject
        {
            ["clientId"] = ClientId,
            ["refreshToken"] = RefreshToken,
        };

        if (driveId is not null)
        {
            config["driveId"] = driveId;
        }

        if (driveType is not null)
        {
            config["driveType"] = driveType;
        }

        return new PartitionConfig("p_onedrive", "od", root, config);
    }

    // ---- scripting helpers -------------------------------------------------

    /// <summary>Answers the Entra token endpoint. The access token is minted on first use, so every scripted
    /// test needs this unless it is testing what happens when the refresh fails.</summary>
    public static ScriptedHandler WithToken(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.Always(
            IsToken,
            _ => Scripted.Json($"{{\"access_token\":{Scripted.Quote(AccessToken)},\"token_type\":\"Bearer\",\"expires_in\":3600}}"));
    }

    /// <summary>Answers the drive probe — <c>GET /me/drive</c> or <c>GET /drives/{id}</c> — with a drive of
    /// the given type and quota.</summary>
    public static ScriptedHandler WithDrive(
        this ScriptedHandler handler,
        string driveType = "business",
        long? total = 1_000_000,
        long? used = 400_000,
        string driveId = "b!drive-id",
        int times = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(IsDrive, _ => Scripted.Json(DriveJson(driveId, driveType, total, used)), times);
    }

    // ---- request matchers --------------------------------------------------

    public static bool IsToken(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && (request.RequestUri?.Host.Contains("login.microsoftonline.com", StringComparison.Ordinal) ?? false);
    }

    /// <summary>The drive document itself — <c>/v1.0/me/drive</c> or <c>/v1.0/drives/{id}</c> — and not one
    /// of the resources underneath it.</summary>
    public static bool IsDrive(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Get
            && request.RequestUri is { } uri
            && uri.Host == GraphHost
            && (uri.AbsolutePath.EndsWith("/me/drive", StringComparison.Ordinal)
                || (uri.AbsolutePath.Contains("/drives/", StringComparison.Ordinal)
                    && !uri.AbsolutePath.Contains("/root", StringComparison.Ordinal)
                    && !uri.AbsolutePath.Contains("/items/", StringComparison.Ordinal)));
    }

    /// <summary>A Graph request of one method whose un-escaped path ends with
    /// <paramref name="pathSuffix"/> — the way the operation tests name an endpoint.</summary>
    public static Func<HttpRequestMessage, bool> IsGraph(HttpMethod method, string pathSuffix)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(pathSuffix);

        return request => request.Method == method
            && request.RequestUri is { } uri
            && uri.Host == GraphHost
            && Decoded(uri).EndsWith(pathSuffix, StringComparison.Ordinal);
    }

    /// <summary>A Graph request of one method whose un-escaped path CONTAINS
    /// <paramref name="fragment"/>.</summary>
    public static Func<HttpRequestMessage, bool> IsGraphContaining(HttpMethod method, string fragment)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(fragment);

        return request => request.Method == method
            && request.RequestUri is { } uri
            && uri.Host == GraphHost
            && Decoded(uri).Contains(fragment, StringComparison.Ordinal);
    }

    /// <summary>The un-escaped path of a request URI: Graph path addressing escapes every segment, and a
    /// matcher that had to spell the escapes would be unreadable.</summary>
    public static string Decoded(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return Uri.UnescapeDataString(uri.AbsolutePath);
    }

    // ---- recorded-request matchers ------------------------------------------

    public static Func<RecordedRequest, bool> WasGraph(HttpMethod method, string pathSuffix)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(pathSuffix);

        return request => request.Method == method
            && request.Uri.Host == GraphHost
            && Decoded(request.Uri).EndsWith(pathSuffix, StringComparison.Ordinal);
    }

    public static Func<RecordedRequest, bool> WasGraphContaining(HttpMethod method, string fragment)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(fragment);

        return request => request.Method == method
            && request.Uri.Host == GraphHost
            && Decoded(request.Uri).Contains(fragment, StringComparison.Ordinal);
    }

    public static IReadOnlyList<RecordedRequest> GraphRequests(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.RequestsMatching(request => request.Uri.Host == GraphHost);
    }

    // ---- response builders -------------------------------------------------

    /// <summary>One <c>driveItem</c>, with only the fields the adapter asks for.</summary>
    public static string ItemJson(
        string id,
        string name,
        long? size = null,
        bool folder = false,
        DateTimeOffset? lastModified = null,
        DateTimeOffset? fileSystemModified = null,
        string? quickXor = null,
        string? sha1 = null,
        string? sha256 = null,
        string? eTag = null)
    {
        var json = new StringBuilder("{\"id\":").Append(Scripted.Quote(id))
            .Append(",\"name\":").Append(Scripted.Quote(name));

        if (size is { } bytes)
        {
            json.Append(",\"size\":").Append(bytes.ToString(CultureInfo.InvariantCulture));
        }

        if (lastModified is { } modified)
        {
            json.Append(",\"lastModifiedDateTime\":").Append(Scripted.Quote(Rfc3339(modified)));
        }

        if (fileSystemModified is { } fsModified)
        {
            json.Append(",\"fileSystemInfo\":{\"lastModifiedDateTime\":").Append(Scripted.Quote(Rfc3339(fsModified))).Append('}');
        }

        if (eTag is not null)
        {
            json.Append(",\"eTag\":").Append(Scripted.Quote(eTag));
        }

        if (folder)
        {
            json.Append(",\"folder\":{\"childCount\":0}");
        }
        else
        {
            json.Append(",\"file\":{\"mimeType\":\"application/octet-stream\"");
            var hashes = new List<string>();
            if (quickXor is not null)
            {
                hashes.Add($"\"quickXorHash\":{Scripted.Quote(quickXor)}");
            }

            if (sha1 is not null)
            {
                hashes.Add($"\"sha1Hash\":{Scripted.Quote(sha1)}");
            }

            if (sha256 is not null)
            {
                hashes.Add($"\"sha256Hash\":{Scripted.Quote(sha256)}");
            }

            if (hashes.Count > 0)
            {
                json.Append(",\"hashes\":{").Append(string.Join(",", hashes)).Append('}');
            }

            json.Append('}');
        }

        return json.Append('}').ToString();
    }

    public static string ChildrenJson(IEnumerable<string> items, string? nextLink = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var next = nextLink is null ? "" : $",\"@odata.nextLink\":{Scripted.Quote(nextLink)}";
        return $"{{\"value\":[{string.Join(",", items)}]{next}}}";
    }

    public static string DriveJson(string id, string driveType, long? total, long? used)
    {
        var quota = new StringBuilder("{");
        if (total is { } capacity)
        {
            quota.Append("\"total\":").Append(capacity.ToString(CultureInfo.InvariantCulture)).Append(',');
        }

        if (used is { } consumed)
        {
            quota.Append("\"used\":").Append(consumed.ToString(CultureInfo.InvariantCulture)).Append(',');
        }

        quota.Append("\"state\":\"normal\"}");

        return $"{{\"id\":{Scripted.Quote(id)},\"driveType\":{Scripted.Quote(driveType)},\"quota\":{quota}}}";
    }

    /// <summary>Graph's own error envelope, optionally with the <c>Retry-After</c> header a throttled
    /// response carries.</summary>
    public static HttpResponseMessage GraphError(
        HttpStatusCode status,
        string? code = null,
        string message = "the provider said no",
        int? retryAfterSeconds = null)
    {
        var body = code is null
            ? $"{{\"error\":{{\"message\":{Scripted.Quote(message)}}}}}"
            : $"{{\"error\":{{\"code\":{Scripted.Quote(code)},\"message\":{Scripted.Quote(message)}}}}}";

        var response = Scripted.Json(body, status);
        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString(CultureInfo.InvariantCulture));
        }

        return response;
    }

    /// <summary>The <c>202 Accepted</c> a <c>POST …/copy</c> answers with: the body is empty and the monitor
    /// URL is the <c>Location</c> header.</summary>
    public static HttpResponseMessage CopyAccepted(string monitorUrl)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("") };
        response.Headers.Location = new Uri(monitorUrl);
        return response;
    }

    /// <summary>A <c>302</c> to a pre-authenticated download URL — what <c>GET …/content</c> really
    /// answers.</summary>
    public static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
        response.Headers.Location = new Uri(location);
        return response;
    }

    public static string Rfc3339(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Pulls a recorded JSON request body apart, so an assertion reads as "the PATCH carried this
    /// conflict behaviour" rather than a substring hunt.</summary>
    public static JsonElement Json(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Hands every <c>CreateClient</c> the one scripted handler, so the factory's own
    /// <see cref="IHttpClientFactory"/> dependency reaches the script rather than the network.</summary>
    private sealed class ScriptedClientFactory(ScriptedHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
