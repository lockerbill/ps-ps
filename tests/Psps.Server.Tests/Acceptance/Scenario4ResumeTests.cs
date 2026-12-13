using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Ids;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 4 (task-7-brief.md), scaled down for unit-test speed: the spec calls for a 3 GiB
/// upload killed at 40 % and resumed; here a 64 MiB file with 8 MiB parts is killed once ≈ 26 MiB (≈ 40 %) have
/// gone out over the wire by a byte-counting client-side handler, rather than after a whole number of parts —
/// the cancellation lands mid-part, the same way a real Ctrl+C would. Re-running the same <c>cp</c> must resume
/// from the server's <c>nextPart</c> rather than restarting at part 1, and the file that ends up stored must
/// hash to the same SHA-256 as the local one. A <c>[Trait("Category","Perf")]</c> variant repeats the same
/// scenario against a 1 GiB file — excluded from the default <c>dotnet test</c> run, but not skipped when run
/// directly.</summary>
public sealed class Scenario4ResumeTests : IAsyncLifetime
{
    private const int PartSize = 8 * 1024 * 1024; // 8 MiB
    private const long DefaultFileSize = 64L * 1024 * 1024; // 64 MiB
    private const long DefaultCancelAfterBytes = 26L * 1024 * 1024; // ≈ 40 % of 64 MiB
    private const long PerfFileSize = 1L * 1024 * 1024 * 1024; // 1 GiB
    private const long PerfCancelAfterBytes = 410L * 1024 * 1024; // ≈ 40 % of 1 GiB, deliberately mid-part

    private readonly ITestOutputHelper _output;
    private PspsFactory _factory = null!;
    private string _workDir = null!;

    public Scenario4ResumeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture));

        _workDir = Path.Combine(Path.GetTempPath(), "psps-tests", "scenario4-" + Ulid.NewString());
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
    public async Task Killed_at_40_percent_resumes_from_next_part_and_final_hash_matches()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunScenarioAsync(DefaultFileSize, DefaultCancelAfterBytes, seed: 42, remoteName: "scenario4.bin", ct);
    }

    [Trait("Category", "Perf")]
    [Fact]
    public async Task Killed_at_40_percent_resumes_from_next_part_and_final_hash_matches_for_a_1_GiB_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        await RunScenarioAsync(PerfFileSize, PerfCancelAfterBytes, seed: 43, remoteName: "scenario4-1gib.bin", ct);

        stopwatch.Stop();
        _output.WriteLine($"1 GiB kill-at-40%-and-resume: {stopwatch.Elapsed.TotalSeconds:F2} s");
    }

    /// <summary>The shared body of both scenarios: write a local file, kill the upload once
    /// <paramref name="cancelAfterBytes"/> have been sent, verify the server really did stop mid-part (the
    /// interrupted run's exit code and the server's own <c>nextPart</c> before the second run), rerun the same
    /// <c>cp</c>, and check the second run's very first PUT is for that <c>nextPart</c> — not part 1 — before
    /// verifying the final stored SHA-256.</summary>
    private async Task RunScenarioAsync(long fileSize, long cancelAfterBytes, int seed, string remoteName, CancellationToken ct)
    {
        var localFile = Path.Combine(_workDir, remoteName);
        var expectedSha256 = await WriteRandomFileAsync(localFile, fileSize, seed, ct);
        var remote = "ps:/vol/" + remoteName;

        var totalParts = (int)((fileSize + PartSize - 1) / PartSize);
        var expectedNextPartAfterKill = (int)(cancelAfterBytes / PartSize) + 1;
        expectedNextPartAfterKill.Should().BeInRange(2, totalParts, "the kill point must land strictly inside the transfer, not on the first or the very last part");

        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var throttle = new ByteBudgetCancellingHandler(cancelAfterBytes, interrupt);
        var firstRunner = new CliRunner((_, key) => throttle.Wrap(_factory, key));

        var interrupted = await firstRunner.RunAsync(interrupt.Token, "cp", "--single-shot-max", "1MiB", localFile, remote);
        interrupted.Exit.Should().Be(ExitCodes.Generic, "the client must observe the cancellation as a failure, not report success");

        var entry = ResumeState.Load(firstRunner.ResumeStatePath).Should().ContainSingle().Subject;

        int nextPartBeforeResume;
        using (var raw = _factory.CreateClient())
        {
            using var status = await raw.GetAsync(UploadsHttp.UploadUri(entry.UploadId), ct);
            nextPartBeforeResume = (await status.JsonAsync(ct)).GetProperty("nextPart").GetInt32();
        }

        nextPartBeforeResume.Should().Be(expectedNextPartAfterKill, "only whole parts up to the kill point should have committed on the server");

        var recorder = new PartNumberRecordingHandler();
        var secondRunner = new CliRunner((_, key) => recorder.Wrap(_factory, key), firstRunner.ResumeStatePath);

        var finished = await secondRunner.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, remote);
        finished.Exit.Should().Be(ExitCodes.Ok, finished.Err);

        recorder.Parts.Should().NotBeEmpty();
        recorder.Parts[0].Should().Be(nextPartBeforeResume, "the resumed run must pick up exactly where the server left off, not restart at part 1");
        recorder.Parts.Should().Equal(Enumerable.Range(nextPartBeforeResume, totalParts - nextPartBeforeResume + 1));

        ResumeState.Load(firstRunner.ResumeStatePath).Should().BeEmpty();

        using var client = _factory.CreateClient();
        using var stat = await client.GetAsync(HttpExtensions.StatUri(remote["ps:".Length..]), ct);
        (await stat.JsonAsync(ct)).GetProperty("sha256").GetString().Should().Be(expectedSha256);
    }

    /// <summary>Streams <paramref name="length"/> pseudo-random bytes straight to disk (never held in memory as
    /// one buffer, CLAUDE.md "never buffer a whole file") while hashing them incrementally, so a 1 GiB Perf file
    /// costs one reusable 1 MiB buffer rather than a gigabyte-sized array.</summary>
    private static async Task<string> WriteRandomFileAsync(string path, long length, int seed, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        var random = new Random(seed);
        var buffer = new byte[bufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            var remaining = length;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(bufferSize, remaining);
                random.NextBytes(buffer.AsSpan(0, chunk));
                await file.WriteAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, chunk);
                remaining -= chunk;
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Wraps the outgoing content of every <c>PUT /v1/uploads/{id}/parts/{n}</c> request in a
    /// byte-counting stream and cancels the shared <see cref="CancellationTokenSource"/> the instant the
    /// cumulative count (across every part sent through this handler) reaches the configured budget — the
    /// in-process stand-in for Ctrl+C landing mid-part rather than between two whole parts.</summary>
    private sealed class ByteBudgetCancellingHandler : DelegatingHandler
    {
        private static readonly Regex PartPath = new(@"^/v1/uploads/[^/]+/parts/(\d+)$", RegexOptions.CultureInvariant);

        private readonly long _cancelAfterBytes;
        private readonly CancellationTokenSource _interrupt;
        private long _totalSent;

        public ByteBudgetCancellingHandler(long cancelAfterBytes, CancellationTokenSource interrupt)
        {
            _cancelAfterBytes = cancelAfterBytes;
            _interrupt = interrupt;
        }

        public HttpClient Wrap(PspsFactory factory, string? key)
        {
            InnerHandler = factory.CreateHandler();
            var client = new HttpClient(this) { BaseAddress = new Uri(factory.BaseAddress) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", string.IsNullOrEmpty(key) ? factory.AdminToken : key);
            return client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put && request.Content is not null && PartPath.IsMatch(request.RequestUri!.AbsolutePath))
            {
                var length = request.Content.Headers.ContentLength;
                var innerStream = await request.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var replacement = new StreamContent(new CountingStream(innerStream, this));
                if (length is { } declared)
                {
                    replacement.Headers.ContentLength = declared;
                }

                request.Content = replacement;
            }

            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        private void OnBytesRead(int count)
        {
            if (count <= 0)
            {
                return;
            }

            var total = Interlocked.Add(ref _totalSent, count);
            if (total >= _cancelAfterBytes)
            {
                _interrupt.Cancel();
            }
        }

        /// <summary>Reports every byte actually read (i.e. about to be written to the wire) to
        /// <see cref="ByteBudgetCancellingHandler.OnBytesRead"/>, and once the owner's budget is exhausted,
        /// refuses to read any further — deterministic regardless of how promptly the HTTP stack itself notices
        /// the cancelled token.</summary>
        private sealed class CountingStream(Stream inner, ByteBudgetCancellingHandler owner) : Stream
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

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (owner._interrupt.IsCancellationRequested)
                {
                    throw new OperationCanceledException(owner._interrupt.Token);
                }

                var read = inner.Read(buffer);
                owner.OnBytesRead(read);
                return read;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (owner._interrupt.IsCancellationRequested)
                {
                    throw new OperationCanceledException(owner._interrupt.Token);
                }

                var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                owner.OnBytesRead(read);
                return read;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>Records the part numbers actually PUT over the wire, in order — used on the resumed run to
    /// prove it started at the server's <c>nextPart</c> instead of re-sending everything from part 1.</summary>
    private sealed class PartNumberRecordingHandler
    {
        private static readonly Regex PartPath = new(@"^/v1/uploads/[^/]+/parts/(\d+)$", RegexOptions.CultureInvariant);

        public List<int> Parts { get; } = [];

        public HttpClient Wrap(PspsFactory factory, string? key)
        {
            var handler = new RecordingHandler(this) { InnerHandler = factory.CreateHandler() };
            var client = new HttpClient(handler) { BaseAddress = new Uri(factory.BaseAddress) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", string.IsNullOrEmpty(key) ? factory.AdminToken : key);
            return client;
        }

        private void Record(HttpRequestMessage request)
        {
            if (request.Method.Method != "PUT")
            {
                return;
            }

            var match = PartPath.Match(request.RequestUri!.AbsolutePath);
            if (match.Success)
            {
                Parts.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            }
        }

        private sealed class RecordingHandler(PartNumberRecordingHandler recorder) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                recorder.Record(request);
                return response;
            }
        }
    }
}
