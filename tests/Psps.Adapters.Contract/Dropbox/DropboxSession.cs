using System.Globalization;
using System.Net;
using System.Text.Json;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>What every Dropbox upload-session test shares. The limits are SHRUNK from Dropbox's 150 MiB to
/// 150 KiB so the brief's shapes (a 200 MiB part as two appends, a 320 MiB put as three) keep their
/// proportions without a test holding hundreds of megabytes: the scripted handler records every body it
/// sees.</summary>
internal static class DropboxSession
{
    public const string SessionId = "AAAAAAAAAAFsZXNzaW9uLTE";

    public const int Kib = 1024;

    /// <summary>150 KiB standing in for 150 MiB.</summary>
    public const int AppendMax = 150 * Kib;

    public static readonly DropboxLimits Limits = DropboxLimits.Default with { SingleShotMax = AppendMax, AppendMax = AppendMax };

    /// <summary>Shaped like every Core session temporary: <c>.psps-upload-&lt;ulid&gt;-&lt;name&gt;</c> beside the
    /// final object, which is what a resumed state's commit path is required to look like.</summary>
    public static readonly ProviderPath TargetPath = ProviderPath.Parse("docs/.psps-upload-01J-big.bin");

    public const string TargetApiPath = "/ps-ps/docs/.psps-upload-01J-big.bin";

    public static readonly DropboxResilienceOptions Retrying = DropboxTestClient.NoResilience with { MaxAttempts = 3 };

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static byte[] TestBytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static string HashOf(byte[] data)
    {
        var hash = new DropboxContentHash();
        hash.Append(data);
        return hash.FinishHex();
    }

    public static DropboxAdapter Adapter(
        ScriptedHandler handler,
        DropboxResilienceOptions? resilience = null,
        DropboxLimits? limits = null,
        TimeProvider? clientTimeProvider = null) =>
        DropboxTestClient.Adapter(handler, resilience: resilience, limits: limits ?? Limits, clientTimeProvider: clientTimeProvider);

    /// <summary>Token and one <c>upload_session/start</c>.</summary>
    public static ScriptedHandler Script() => new ScriptedHandler().WithToken().WithStart();

    public static ScriptedHandler WithStart(this ScriptedHandler handler, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(IsSession("start"), _ => Scripted.Json($"{{\"session_id\":{Scripted.Quote(SessionId)}}}"), times);
    }

    /// <summary>Answers <paramref name="count"/> appends with Dropbox's success (<c>null</c>).</summary>
    public static ScriptedHandler AcceptAppends(this ScriptedHandler handler, int count)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(IsSession("append_v2"), _ => Scripted.Json("null"), count);
    }

    public static ScriptedHandler WithFinish(this ScriptedHandler handler, long size, string? contentHash, string id = "id:FINISHED")
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.On(
            IsSession("finish"),
            _ => Scripted.Json(DropboxTestClient.FileJson(id, "big.bin", size, TargetApiPath, contentHash: contentHash)));
    }

    /// <summary><c>incorrect_offset</c>, carrying the offset Dropbox actually holds.</summary>
    public static HttpResponseMessage IncorrectOffset(long correct) =>
        DropboxTestClient.DropboxError(
            HttpStatusCode.Conflict,
            "incorrect_offset",
            "{\".tag\":\"incorrect_offset\",\"correct_offset\":" + correct.ToString(CultureInfo.InvariantCulture) + "}");

    public static Func<HttpRequestMessage, bool> IsSession(string step) =>
        DropboxTestClient.IsContent("files/upload_session/" + step);

    public static Func<RecordedRequest, bool> WasSession(string step) =>
        DropboxTestClient.WasContent("files/upload_session/" + step);

    public static IReadOnlyList<RecordedRequest> Appends(this ScriptedHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.RequestsMatching(WasSession("append_v2"));
    }

    /// <summary>The cursor offset a recorded append or finish carried.</summary>
    public static long CursorOffset(this RecordedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Arg().GetProperty("cursor").GetProperty("offset").GetInt64();
    }

    public static JsonElement State(IUploadSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return JsonDocument.Parse(session.Serialize()).RootElement.Clone();
    }

    /// <summary>One part written and serialised — where every resume and rewind test starts.</summary>
    public static async Task<(string State, byte[] Payload)> WriteOnePartAsync(DropboxAdapter adapter, ScriptedHandler handler, int size = 100 * Kib, long? total = null, int seed = 31)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(handler);

        var payload = TestBytes(size, seed);
        handler.AcceptAppends(1);

        await using var live = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions(), Ct);
        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        return (live.Serialize(), payload);
    }
}
