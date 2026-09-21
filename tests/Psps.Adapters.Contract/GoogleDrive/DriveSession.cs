using System.Text.Json;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>What every Drive resumable-upload test shares: the fake session URI, limits shrunk so one part
/// splits into two chunks, and the canned answers to the chunk PUTs. Its own class because a test class
/// cannot hold an extension method — the test files pull it in with <c>using static</c>.</summary>
internal static class DriveSession
{
    /// <summary>The <c>Location</c> the initiate hands back, and the URI every chunk, probe, final PUT and
    /// abort then goes to.</summary>
    public const string SessionUri = "https://upload.example.test/resumable/session-1";

    /// <summary>A part the caller sends that does NOT land on the 256 KiB grid, so a tail always exists:
    /// 5 MiB is itself a multiple of 256 KiB and would leave nothing behind.</summary>
    public const int PartSize = (5 * 1024 * 1024) + 100_000;

    /// <summary>How much of <see cref="PartSize"/> is on the grid and therefore goes out as chunks.</summary>
    public const int Aligned = 5 * 1024 * 1024;

    /// <summary>What is left over and carried in memory until the next part or the completion.</summary>
    public const int Tail = PartSize - Aligned;

    /// <summary>Drive's real alignment with a 4 MiB chunk, so one 5 MiB part is cut into two PUTs and the
    /// split is visible in the assertions.</summary>
    public static readonly GoogleDriveLimits Limits =
        new(MultipartMax: 5L << 20, ChunkAlignment: 256L << 10, ChunkSize: 4L << 20, PageSize: 1000);

    public static readonly ProviderPath TargetPath = ProviderPath.Parse("big.bin");

    /// <summary>Three attempts and no backoff: a test that has to prove something is NOT retried needs a
    /// pipeline that would have retried it.</summary>
    public static readonly GoogleDriveResilienceOptions Retrying = new(
        ConcurrencyLimit: 4,
        QueueLimit: 64,
        MaxAttempts: 3,
        BaseDelay: TimeSpan.Zero,
        MaxDelay: TimeSpan.Zero,
        BreakerFailures: 1000,
        BreakDuration: GoogleDriveTestClient.MinBreakDuration);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static byte[] TestBytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Token, partition root and one resumable initiate — what every session test needs before it
    /// can say anything of its own.</summary>
    public static ScriptedHandler Script() => new ScriptedHandler().WithToken().WithRoot().WithResumableSession(SessionUri);

    public static GoogleDriveAdapter Adapter(ScriptedHandler handler, GoogleDriveResilienceOptions? resilience = null) =>
        GoogleDriveTestClient.Adapter(handler, resilience, limits: Limits);

    /// <summary>Answers the chunk PUTs that carry one part's aligned bytes, each with the committed range
    /// Drive would report after it.</summary>
    public static ScriptedHandler AcceptChunks(this ScriptedHandler handler, long through)
    {
        ArgumentNullException.ThrowIfNull(handler);

        for (var committed = Limits.ChunkSize; committed < through; committed += Limits.ChunkSize)
        {
            var at = committed;
            handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(at));
        }

        return handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(through));
    }

    /// <summary>The session's serialised state, parsed — so a test reads a field rather than a substring.</summary>
    public static JsonElement State(IUploadSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return JsonDocument.Parse(session.Serialize()).RootElement.Clone();
    }

    /// <summary>One part written and serialised: the state the resume and rewind tests start from, with the
    /// payload it was built out of.</summary>
    public static async Task<(string State, byte[] Payload)> WriteOnePartAsync(GoogleDriveAdapter adapter, long? total = null, int seed = 31)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var payload = TestBytes(PartSize, seed);

        await using var live = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions("text/plain"), Ct);
        await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        return (live.Serialize(), payload);
    }

    /// <summary>A session that has written one part, been serialised and rehydrated — where every rewind
    /// test starts — with the status probe scripted to whatever Drive is pretending to hold. The adapter
    /// comes back too, because it owns the scripted client and the caller has to dispose it.</summary>
    public static async Task<(GoogleDriveAdapter Adapter, IUploadSession Session)> ResumedAsync(
        ScriptedHandler handler,
        long? probeCommitted = null,
        Func<HttpRequestMessage, HttpResponseMessage>? probe = null,
        long? total = null)
    {
        var adapter = Adapter(handler);
        var (state, _) = await WriteOnePartAsync(adapter, total, seed: 21);

        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            probe ?? (_ => Scripted.Incomplete(probeCommitted!.Value)));

        return (adapter, await adapter.ResumeUploadAsync(state, Ct));
    }
}
