using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps cp</c>'s resumable path (FS §6.2, §17): a file above <c>--single-shot-max</c> goes up part
/// by part, and an interrupted run picks the session back up from the resume-state file instead of starting
/// over. The server's part size is pinned to 1 MiB so a 5 MiB file is exactly five parts.</summary>
public sealed class ResumableCpTests : IAsyncLifetime
{
    private const int PartSize = 1024 * 1024;
    private const int FileSize = 5 * PartSize;

    private PspsFactory _factory = null!;
    private string _workDir = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture));

        _workDir = Path.Combine(Path.GetTempPath(), "psps-tests", "resumable-cp-" + Ulid.NewString());
        Directory.CreateDirectory(_workDir);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try
        {
            Directory.Delete(_workDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_file_above_the_threshold_is_uploaded_in_parts()
    {
        var ct = TestContext.Current.CancellationToken;
        var (localFile, payload) = WriteLocalFile("big.bin", FileSize, seed: 31);

        var recorder = new PartRecorder();
        var runner = NewRunner(recorder);

        var result = await runner.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/big.bin");

        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        recorder.Parts.Should().Equal([1, 2, 3, 4, 5]);

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/vol/big.bin", ct)).Should().Equal(payload);

        ResumeState.Load(runner.ResumeStatePath).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_below_the_threshold_still_uses_a_single_shot_upload()
    {
        var ct = TestContext.Current.CancellationToken;
        var (localFile, payload) = WriteLocalFile("small.bin", 64 * 1024, seed: 32);

        var recorder = new PartRecorder();
        var runner = NewRunner(recorder);

        var result = await runner.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/small.bin");

        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        recorder.Parts.Should().BeEmpty();

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/vol/small.bin", ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task An_interrupted_upload_resumes_at_the_next_part()
    {
        var ct = TestContext.Current.CancellationToken;
        var (localFile, payload) = WriteLocalFile("resumed.bin", FileSize, seed: 33);

        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstRecorder = new PartRecorder { CancelAfterParts = 2, Interrupt = interrupt };
        var runner = NewRunner(firstRecorder);

        var interrupted = await runner.RunAsync(interrupt.Token, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/resumed.bin");

        interrupted.Exit.Should().Be(ExitCodes.Generic);
        firstRecorder.Parts.Should().Equal([1, 2]);

        var entry = ResumeState.Load(runner.ResumeStatePath).Should().ContainSingle().Subject;
        entry.RemotePath.Should().Be("/vol/resumed.bin");
        entry.Size.Should().Be(FileSize);

        using (var raw = _factory.CreateClient())
        {
            using var status = await raw.GetAsync(UploadsHttp.UploadUri(entry.UploadId), ct);
            (await status.JsonAsync(ct)).GetProperty("nextPart").GetInt32().Should().Be(3);
        }

        var secondRecorder = new PartRecorder();
        var resumedRunner = NewRunner(secondRecorder, runner.ResumeStatePath);

        var finished = await resumedRunner.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/resumed.bin");

        finished.Exit.Should().Be(ExitCodes.Ok, finished.Err);
        secondRecorder.Parts.Should().Equal([3, 4, 5]);
        ResumeState.Load(runner.ResumeStatePath).Should().BeEmpty();

        using var client = _factory.CreateClient();
        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/resumed.bin"), ct);
        (await stat.JsonAsync(ct)).GetProperty("sha256").GetString()
            .Should().Be(Convert.ToHexStringLower(SHA256.HashData(payload)));

        (await client.GetBytesAsync("/vol/resumed.bin", ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task A_changed_local_file_starts_a_new_upload_instead_of_resuming()
    {
        var ct = TestContext.Current.CancellationToken;
        var (localFile, _) = WriteLocalFile("changed.bin", FileSize, seed: 34);

        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstRecorder = new PartRecorder { CancelAfterParts = 2, Interrupt = interrupt };
        var runner = NewRunner(firstRecorder);

        await runner.RunAsync(interrupt.Token, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/changed.bin");
        firstRecorder.Parts.Should().Equal([1, 2]);

        var abandonedEntry = ResumeState.Load(runner.ResumeStatePath).Should().ContainSingle().Subject;

        // Same name, different content and length: the recorded session describes bytes that no longer exist,
        // so it must be dropped rather than resumed on top of the old ones.
        var payload = TestData.RandomBytes(FileSize + 4096, seed: 35);
        await File.WriteAllBytesAsync(localFile, payload, ct);

        var secondRecorder = new PartRecorder();
        var secondRunner = NewRunner(secondRecorder, runner.ResumeStatePath);

        var result = await secondRunner.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/changed.bin");

        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        secondRecorder.Parts.Should().Equal([1, 2, 3, 4, 5, 6]);
        ResumeState.Load(secondRunner.ResumeStatePath).Should().BeEmpty();

        using var raw = _factory.CreateClient();
        (await raw.GetBytesAsync("/vol/changed.bin", ct)).Should().Equal(payload);

        // The abandoned session must be aborted, not merely forgotten client-side: its reservation and
        // provider temp object would otherwise sit until the 24 h TTL reaps them (task-6-report.md fix
        // round 1, Finding 1).
        using var listResponse = await raw.GetAsync("/v1/uploads?all=true", ct);
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await listResponse.JsonAsync(ct)).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("uploadId").GetString())
            .ToList();
        items.Should().NotContain(abandonedEntry.UploadId, "the abandoned session should have been aborted, not left to expire");

        using var partitionResponse = await raw.GetAsync("/v1/partitions/local-1", ct);
        partitionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await partitionResponse.JsonAsync(ct)).GetProperty("reservedBytes").GetInt64().Should().Be(
            0,
            "the second (completed) upload released its own reservation and the first (aborted) one should not still hold its reservation either");
    }

    private CliRunner NewRunner(PartRecorder recorder, string? resumeStatePath = null) =>
        new((_, key) => recorder.Wrap(_factory, key), resumeStatePath);

    private (string Path, byte[] Bytes) WriteLocalFile(string name, int size, int seed)
    {
        var payload = TestData.RandomBytes(size, seed);
        var path = Path.Combine(_workDir, name);
        File.WriteAllBytes(path, payload);
        return (path, payload);
    }

    /// <summary>Wraps the factory's <see cref="HttpClient"/> so the test can see which upload parts actually
    /// went over the wire, and optionally trip a cancellation once a given number of them have been answered —
    /// the in-process stand-in for Ctrl+C halfway through a big upload.</summary>
    private sealed class PartRecorder
    {
        private static readonly Regex PartPath = new(@"^/v1/uploads/[^/]+/parts/(\d+)$", RegexOptions.CultureInvariant);

        public List<int> Parts { get; } = [];

        public int? CancelAfterParts { get; init; }

        public CancellationTokenSource? Interrupt { get; init; }

        public HttpClient Wrap(PspsFactory factory, string? key)
        {
            var handler = new RecordingHandler(this) { InnerHandler = factory.CreateHandler() };
            var client = new HttpClient(handler) { BaseAddress = new Uri(factory.BaseAddress) };
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", string.IsNullOrEmpty(key) ? factory.AdminToken : key);
            return client;
        }

        private void Record(HttpRequestMessage request)
        {
            if (request.Method != HttpMethod.Put)
            {
                return;
            }

            var match = PartPath.Match(request.RequestUri!.AbsolutePath);
            if (!match.Success)
            {
                return;
            }

            Parts.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));

            if (CancelAfterParts is { } limit && Parts.Count >= limit)
            {
                Interrupt?.Cancel();
            }
        }

        private sealed class RecordingHandler(PartRecorder recorder) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

                // Recorded AFTER the response so the count reflects parts the server actually accepted; a
                // cancellation that follows therefore lands between two parts, not inside one.
                recorder.Record(request);
                return response;
            }
        }
    }
}
