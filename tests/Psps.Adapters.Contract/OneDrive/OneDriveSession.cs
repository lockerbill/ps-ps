using System.Globalization;
using System.Net;
using System.Text.Json;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>What every OneDrive resumable-upload test shares: the fake upload URL, limits shrunk so one
/// part splits into two fragments, and the canned answers to the fragment PUTs. Its own class because a
/// test class cannot hold an extension method — the test files pull it in with <c>using static</c>.</summary>
internal static class OneDriveSession
{
    /// <summary>The <c>uploadUrl</c> the initiate hands back, and the URL every fragment, probe, completing
    /// PUT and cancel then goes to. Pre-authenticated: nothing sent here may carry an
    /// <c>Authorization</c> header.</summary>
    public const string UploadUrl = "https://upload.example.test/graph/session-1";

    /// <summary>A part the caller sends that does NOT land on the 320 KiB grid, so a tail always
    /// exists.</summary>
    public const int PartSize = (5 * 1024 * 1024) + 100_000;

    /// <summary>How much of <see cref="PartSize"/> is on the grid and therefore goes out as fragments.</summary>
    public const int Aligned = 5 * 1024 * 1024;

    /// <summary>What is left over and carried in memory until the next part or the completion.</summary>
    public const int Tail = PartSize - Aligned;

    /// <summary>Graph's real 320 KiB grid.</summary>
    public const int Alignment = 320 * 1024;

    /// <summary>Ten alignment units rather than the production thirty-two, so one 5 MiB part is cut into
    /// two PUTs and the split is visible in the assertions.</summary>
    public const int FragmentSize = 10 * Alignment;

    public static readonly OneDriveLimits Limits = OneDriveLimits.Default with { FragmentSize = FragmentSize };

    public static readonly ProviderPath TargetPath = ProviderPath.Parse("big.bin");

    /// <summary>Three attempts and no backoff: a test that has to prove something is NOT retried needs a
    /// pipeline that would have retried it.</summary>
    public static readonly OneDriveResilienceOptions Retrying = OneDriveTestClient.NoResilience with
    {
        MaxAttempts = 3,
    };

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static byte[] TestBytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Token and one <c>createUploadSession</c> — what every session test needs before it can say
    /// anything of its own.</summary>
    public static ScriptedHandler Script() => new ScriptedHandler().WithToken().WithUploadSession();

    public static OneDriveAdapter Adapter(
        ScriptedHandler handler,
        OneDriveResilienceOptions? resilience = null,
        string driveType = "business",
        OneDriveLimits? limits = null,
        TimeProvider? clientTimeProvider = null) =>
        OneDriveTestClient.Adapter(handler, driveType, resilience, limits ?? Limits, clientTimeProvider: clientTimeProvider);

    /// <summary>Answers the <c>createUploadSession</c> POST with <see cref="UploadUrl"/>.</summary>
    public static ScriptedHandler WithUploadSession(this ScriptedHandler handler, string url = UploadUrl, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(
            IsCreateSession,
            _ => Scripted.Json($"{{\"uploadUrl\":{Scripted.Quote(url)},\"expirationDateTime\":\"2026-09-22T00:00:00Z\"}}"),
            times);
    }

    /// <summary>Answers the fragment PUTs that carry one part's aligned bytes, each with the
    /// <c>nextExpectedRanges</c> Graph would report after it.</summary>
    public static ScriptedHandler AcceptFragments(this ScriptedHandler handler, long from, long through, long total)
    {
        ArgumentNullException.ThrowIfNull(handler);

        for (var at = from; at < through;)
        {
            at = Math.Min(at + FragmentSize, through);
            var next = at;
            handler.On(IsUpload(HttpMethod.Put), _ => Accepted(next, total));
        }

        return handler;
    }

    /// <summary>Graph's answer to a fragment it took but that did not finish the object: <c>202</c> and the
    /// range it wants next.</summary>
    public static HttpResponseMessage Accepted(long nextStart, long total) =>
        Scripted.Json(
            $"{{\"expirationDateTime\":\"2026-09-22T00:00:00Z\",\"nextExpectedRanges\":[{Scripted.Quote(Range(nextStart, total))}]}}",
            HttpStatusCode.Accepted);

    /// <summary>The same document a <c>GET uploadUrl</c> answers with — the probe
    /// <see cref="IUploadSession.RewindAsync"/> reconciles ADR-0017's crash window from.</summary>
    public static HttpResponseMessage Status(long committed, long total) => Accepted(committed, total);

    public static bool IsCreateSession(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && OneDriveTestClient.Decoded(uri).EndsWith(":/createUploadSession", StringComparison.Ordinal);
    }

    /// <summary>A request to the upload URL itself: the fragments, the probe, the completion and the
    /// cancel.</summary>
    public static Func<HttpRequestMessage, bool> IsUpload(HttpMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        return request => request.Method == method
            && string.Equals(request.RequestUri?.ToString(), UploadUrl, StringComparison.Ordinal);
    }

    /// <summary>The <see cref="RecordedRequest"/> twin of <see cref="IsUpload"/>.</summary>
    public static Func<RecordedRequest, bool> WasUpload(HttpMethod method)
    {
        ArgumentNullException.ThrowIfNull(method);
        return request => request.Method == method && string.Equals(request.Uri.ToString(), UploadUrl, StringComparison.Ordinal);
    }

    public static IReadOnlyList<RecordedRequest> UploadPuts(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.RequestsMatching(WasUpload(HttpMethod.Put));
    }

    /// <summary>The session's serialised state, parsed — so a test reads a field rather than a substring.</summary>
    public static JsonElement State(IUploadSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return JsonDocument.Parse(session.Serialize()).RootElement.Clone();
    }

    /// <summary>One part written and serialised: the state the resume and rewind tests start from, with the
    /// payload it was built out of.</summary>
    public static async Task<(string State, byte[] Payload)> WriteOnePartAsync(OneDriveAdapter adapter, long total = PartSize, int seed = 31)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var payload = TestBytes(PartSize, seed);

        await using var live = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions("text/plain"), Ct);
        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        return (live.Serialize(), payload);
    }

    /// <summary>A session that has written one part, been serialised and rehydrated — where every rewind
    /// test starts — with the status probe scripted to whatever Graph is pretending to hold. The adapter
    /// comes back too, because it owns the scripted client and the caller has to dispose it.</summary>
    public static async Task<(OneDriveAdapter Adapter, IUploadSession Session)> ResumedAsync(
        ScriptedHandler handler,
        long? probeCommitted = null,
        Func<HttpRequestMessage, HttpResponseMessage>? probe = null,
        long total = PartSize)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var adapter = Adapter(handler);
        var (state, _) = await WriteOnePartAsync(adapter, total, seed: 21);

        handler.On(IsUpload(HttpMethod.Get), probe ?? (_ => Status(probeCommitted!.Value, total)));

        return (adapter, await adapter.ResumeUploadAsync(state, Ct));
    }

    public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>One entry of <c>nextExpectedRanges</c>. Graph leaves the end open once the start is the only
    /// thing left to say.</summary>
    private static string Range(long start, long total) =>
        start >= total ? $"{Text(start)}-" : $"{Text(start)}-{Text(total - 1)}";
}
