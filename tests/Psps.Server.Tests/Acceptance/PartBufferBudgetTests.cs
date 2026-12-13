using System.Globalization;
using System.Net;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>task-7-brief.md's part-buffer-budget acceptance test (DS §6.3): with
/// <c>upload.partBufferBytes</c> set to exactly two parts, parts sent out of order in reverse fill the buffer
/// to its budget, a part that would overflow it is refused with <c>PartOutOfOrder</c> rather than accepted, and
/// once the missing parts arrive everything already sitting in the buffer drains in order. Throughout, a
/// background poll of the <c>&lt;dataDir&gt;/partbuf</c> directory's total size never observes more than the
/// budget, and the directory is empty once the upload completes.
///
/// <para>The true sequence traced against <see cref="Psps.Core.Services.PartBufferService"/> and
/// <c>UploadSessionService.Parts.WritePartAsync</c> differs slightly from the brief's own summary ("after part 1
/// arrives everything drains in order"): parts 2 and 3 are never actually buffered — both attempts to buffer
/// them were refused with 409 before part 1 ever arrived — so the client must resend parts 2 and 3 itself; only
/// then do the already-buffered parts 4 and 5 drain automatically behind part 3. That is exactly what this test
/// sends and asserts; see task-7-report.md for the same note as a concern rather than a silently bent
/// assertion.</para></summary>
public sealed class PartBufferBudgetTests : IAsyncLifetime
{
    private const int PartSize = 64 * 1024; // 64 KiB
    private const int PartCount = 5;
    private const long Budget = 2L * PartSize;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture);
            o.ExtraConfig["Upload:PartBufferBytes"] = Budget.ToString(CultureInfo.InvariantCulture);
        });

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Reverse_order_parts_never_exceed_the_budget_and_the_buffer_ends_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(PartSize * PartCount, seed: 55);
        var parts = SplitIntoEqualParts(payload, PartSize);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/reverse-parts.bin", payload.Length, ct);

        var partbufRoot = Path.Combine(_factory.DataDir, "partbuf");
        await using var poller = new DirectorySizePoller(partbufRoot);

        // Parts 5 and 4 arrive first, in reverse order: the budget (2 x part size) has room for both, so both
        // are accepted and buffered.
        foreach (var partNumber in new[] { 5, 4 })
        {
            using var response = await client.PutPartAsync(session.UploadId, partNumber, parts[partNumber - 1], ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"part {partNumber} fits within the still-empty buffer budget");
            (await response.JsonAsync(ct)).GetProperty("buffered").GetBoolean().Should().BeTrue($"part {partNumber} arrived ahead of part 1, so it must be held rather than forwarded");
        }

        // The buffer now holds exactly the budget (parts 4 and 5): parts 3 and then 2 each need another whole
        // part's worth of room, which is not there, so both are refused with the part the server actually
        // wants next.
        foreach (var partNumber in new[] { 3, 2 })
        {
            using var response = await client.PutPartAsync(session.UploadId, partNumber, parts[partNumber - 1], ct);
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"part {partNumber} would push the buffer over budget");

            var envelope = await Envelope.ReadAsync(response, ct);
            envelope.Code.Should().Be("PartOutOfOrder");
            envelope.Details!.Value.GetProperty("nextPart").GetInt32().Should().Be(1);
        }

        // Part 1 forwards straight through. Draining looks for a buffered part 2 next and finds none (it was
        // never accepted above), so nothing drains yet.
        using (var first = await client.PutPartAsync(session.UploadId, 1, parts[0], ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            (await first.JsonAsync(ct)).GetProperty("nextPart").GetInt32().Should().Be(2);
        }

        // Part 2 likewise has to be resent by the client (it was never buffered); draining then looks for a
        // buffered part 3 and again finds none.
        using (var second = await client.PutPartAsync(session.UploadId, 2, parts[1], ct))
        {
            second.StatusCode.Should().Be(HttpStatusCode.OK);
            (await second.JsonAsync(ct)).GetProperty("nextPart").GetInt32().Should().Be(3);
        }

        // Part 3 forwards, and NOW draining finds parts 4 and 5 already sitting in the buffer and forwards both
        // in order, each time deleting its buffer file.
        using (var third = await client.PutPartAsync(session.UploadId, 3, parts[2], ct))
        {
            third.StatusCode.Should().Be(HttpStatusCode.OK);
            (await third.JsonAsync(ct)).GetProperty("nextPart").GetInt32().Should().Be(6);
        }

        using var complete = await client.CompleteUploadAsync(session.UploadId, UploadsApiTests.Sha256(payload), ct);
        complete.StatusCode.Should().Be(HttpStatusCode.Created);

        var maxObservedBytes = await poller.StopAsync();

        maxObservedBytes.Should().BeGreaterThan(0, "the poll must actually have caught the buffer holding parts 4 and 5 at some point");
        maxObservedBytes.Should().BeLessThanOrEqualTo(Budget, "the partbuf directory must never hold more than upload.partBufferBytes");
        DirectorySize(partbufRoot).Should().Be(0, "every buffer file must be gone once the upload has completed");
    }

    /// <summary>Splits <paramref name="payload"/> into exactly <paramref name="partSize"/>-sized 0-based
    /// slices; <paramref name="payload"/>'s length must be an exact multiple of <paramref name="partSize"/>
    /// (true for every part sent by this test — there is no short last part here).</summary>
    private static byte[][] SplitIntoEqualParts(byte[] payload, int partSize)
    {
        var count = payload.Length / partSize;
        var parts = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            parts[i] = payload[(i * partSize)..((i + 1) * partSize)];
        }

        return parts;
    }

    private static long DirectorySize(string root)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The file was deleted (drained) between being listed and being measured — not a leak,
                    // just a race with the poll itself.
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Repeatedly measures <see cref="DirectorySize"/> on a background task until
    /// <see cref="StopAsync"/> is called, tracking the maximum size observed — a bounded, no-fixed-sleep way to
    /// prove the on-disk buffer never grows past its budget without pausing the test's own request/response
    /// sequence to check.</summary>
    private sealed class DirectorySizePoller : IAsyncDisposable
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(5);

        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private long _maxBytes;
        private bool _stopped;

        public DirectorySizePoller(string root)
        {
            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    Observe(root);
                    try
                    {
                        await Task.Delay(PollInterval, _stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                // One last look after being asked to stop, so a spike between the last poll and the caller's
                // final request is not missed.
                Observe(root);

                void Observe(string dir)
                {
                    var size = DirectorySize(dir);
                    if (size > Volatile.Read(ref _maxBytes))
                    {
                        Volatile.Write(ref _maxBytes, size);
                    }
                }
            });
        }

        public async Task<long> StopAsync()
        {
            _stopped = true;
            await _stop.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
            return Volatile.Read(ref _maxBytes);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_stopped)
            {
                await StopAsync().ConfigureAwait(false);
            }

            _stop.Dispose();
        }
    }
}
