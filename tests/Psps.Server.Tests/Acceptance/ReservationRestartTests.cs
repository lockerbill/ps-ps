using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>Reservation reconciliation after a mid-upload restart (task-7-brief.md; IMPLEMENTATION_PLAN.md M2
/// acceptance line: "killing the server mid-upload and restarting leaves reserved_bytes at 0";
/// <c>ReservationService.ReconcileAtStartupAsync</c>). FS §5.4 step 6 reserves the declared size on the chosen
/// partition and only then starts forwarding the body, so a PUT whose body stalls after the first chunk still
/// reserves the full <c>Content-Length</c> up front. Restarting the server over the same data directory (which
/// stops and disposes the current app — the stalled request is left blocked on a body that never arrives and
/// so never runs its own release path — then boots a fresh one) must run startup reconciliation and drop that
/// now-orphaned "request"-kind reservation.</summary>
public sealed class ReservationRestartTests : IAsyncLifetime
{
    private const long PartitionCapacity = 32L * 1024 * 1024;
    private const long DeclaredContentLength = 8L * 1024 * 1024;
    private const int FirstChunkBytes = 1024 * 1024;

    // The server's *default* headroom is 512 MiB / 2 % (FS §5.4), which is larger than this test's whole
    // partition — with the default in force every upload here would be refused 507 before any reservation was
    // taken. Scale the headroom down the same way Scenario1PlacementTests does (512 KiB / 2 %) so the 8 MiB
    // declared length comfortably fits and placement actually reserves.
    private const long HeadroomBytesSetting = 512 * 1024;
    private const double HeadroomPercentSetting = 2;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.PartitionCapacityBytes = PartitionCapacity);

        using var client = _factory.CreateClient();
        using var patch = await client.PatchAsJsonAsync(
            "/v1/partitions/local-1",
            new { headroomBytes = HeadroomBytesSetting, headroomPercent = HeadroomPercentSetting },
            PspsJsonOptions.Web,
            TestContext.Current.CancellationToken);
        patch.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Restart_mid_upload_drops_the_reservation_and_leaves_used_bytes_at_zero()
    {
        var ct = TestContext.Current.CancellationToken;

        using var uploadClient = _factory.CreateClient();
        var content = new StallingContent(DeclaredContentLength, FirstChunkBytes);
        var uploadTask = Task.Run(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, HttpExtensions.ContentUri("/vol/stalled.bin")) { Content = content };
            return await uploadClient.SendAsync(request, ct).ConfigureAwait(false);
        }, ct);

        // Wait for the first chunk to actually go out, so the request is genuinely mid-transfer (not merely
        // "about to start") by the time reservedBytes is polled below. Bounded: if the server rejects the
        // request without ever reading the body, this write never completes and the test must fail rather
        // than hang.
        await AwaitFirstChunkAsync(content, uploadTask);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        long reservedBytes;
        do
        {
            reservedBytes = await GetPartitionLongAsync("local-1", "reservedBytes", ct);
            if (reservedBytes == DeclaredContentLength)
            {
                break;
            }

            await Task.Delay(50, ct);
        }
        while (DateTime.UtcNow < deadline);

        reservedBytes.Should().Be(
            DeclaredContentLength,
            "the prepare step reserves the full declared Content-Length before any body bytes are forwarded (FS §5.4 step 6)");

        // "Kill" the server: RestartAsync stops and disposes the current app (the stalled upload is blocked on
        // a body chunk that never arrives, so it never reaches its own reservation-release path) and boots a
        // fresh one over the same data directory — the index, and so the orphaned reservation row, survives
        // because it lives in <DataDir>/psps.db.
        await _factory.RestartAsync().WaitAsync(Bound, CancellationToken.None);

        (await GetPartitionLongAsync("local-1", "reservedBytes", ct)).Should().Be(
            0,
            "startup reconciliation drops every 'request'-kind reservation on boot — no process can still be alive to release it");
        (await GetPartitionLongAsync("local-1", "usedBytes", ct)).Should().Be(
            0,
            "the stalled upload never completed, so nothing was ever added to usedBytes");

        // Let the stalled request's own task settle now that the server it was talking to is gone, so it does
        // not surface as an unobserved task exception later. Release() makes the still-blocked body writer
        // throw; in practice TestServer's client handler keeps the (server-less) request parked anyway, so
        // this bound is normally reached — it is a settle window, not an assertion, and disposing
        // uploadClient at the end of the method tears the request down for good either way.
        content.Release();
        try
        {
            (await uploadTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Dispose();
        }
        catch (Exception)
        {
            // Expected: the connection the stalled PUT was on is gone once the old app was disposed, and the
            // body writer throws on release either way.
        }

        // M6's cleanup job (TempObjectCleanup) removes a leftover `.psps-upload-*` temp file; whether one
        // remains here is not asserted either way (task-7-brief.md), only recorded for the acceptance report.
        var uploadDir = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol");
        _ = Directory.Exists(uploadDir) ? Directory.GetFiles(uploadDir, ".psps-upload-*") : [];
    }

    /// <summary>Waits for the stalling body's first chunk to be written, but never longer than
    /// <see cref="Bound"/> — and gives up early if the request itself has already completed (which means the
    /// server answered without draining the body, e.g. a 507 from placement, so the chunk will never land).
    /// </summary>
    private static async Task AwaitFirstChunkAsync(StallingContent content, Task<HttpResponseMessage> uploadTask)
    {
        var finished = await Task.WhenAny(content.FirstChunkWritten, uploadTask, Task.Delay(Bound)).ConfigureAwait(false);

        if (ReferenceEquals(finished, content.FirstChunkWritten))
        {
            return;
        }

        if (ReferenceEquals(finished, uploadTask))
        {
            var status = uploadTask.IsCompletedSuccessfully ? uploadTask.Result.StatusCode.ToString() : "faulted";
            throw new InvalidOperationException(
                $"The stalled PUT completed ({status}) before its first body chunk was consumed — the server never started forwarding a body, so no reservation was taken.");
        }

        throw new TimeoutException($"The stalled PUT's first body chunk was not consumed within {Bound.TotalSeconds:0} seconds.");
    }

    private async Task<long> GetPartitionLongAsync(string idOrName, string property, CancellationToken ct)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync($"/v1/partitions/{idOrName}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        return json.GetProperty(property).GetInt64();
    }

    /// <summary>Writes <paramref name="firstChunkBytes"/> bytes then blocks until <see cref="Release"/> is
    /// called, at which point it throws <see cref="IOException"/> so the request faults promptly instead of
    /// trying to push the remaining bytes into a connection whose server is already gone.
    /// <see cref="TryComputeLength"/> reports <paramref name="totalLength"/> (the framework reads this to
    /// populate the outgoing <c>Content-Length</c> header, same as <c>FilesApiTests.NoLengthContent</c> does
    /// the opposite to force one off) so the server's declared length — and therefore the reservation — is the
    /// full 8 MiB even though only 1 MiB is ever actually sent.</summary>
    private sealed class StallingContent(long totalLength, int firstChunkBytes) : HttpContent
    {
        private readonly TaskCompletionSource _firstChunkWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstChunkWritten => _firstChunkWritten.Task;

        public void Release() => _release.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var bytes = new byte[firstChunkBytes];
            new Random(20260904).NextBytes(bytes);
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            _firstChunkWritten.TrySetResult();

            await _release.Task.ConfigureAwait(false);
            throw new IOException("The stalled upload was released by the test; the rest of the body is never sent.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = totalLength;
            return true;
        }
    }
}
