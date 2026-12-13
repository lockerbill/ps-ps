using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Streams;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Perf;

/// <summary>M1 performance smoke (task-8-brief.md, DESIGN_SPEC.md §14 "Performance smoke"): a 1 GiB file is
/// uploaded and downloaded through a real Kestrel listener (a real socket, not <c>TestServer</c>) to prove the
/// proxy streams end to end without buffering a whole file in memory (CLAUDE.md "never buffer a whole file").
/// The payload is generated and verified on the fly by a seeded pseudo-random stream so the test itself never
/// allocates the full 1 GiB.</summary>
[Trait("Category", "Perf")]
public sealed class LargeTransferTests : IAsyncLifetime
{
    private const long FileSizeBytes = 1L << 30; // 1 GiB
    private const int DownloadChunkBytes = 80 * 1024;
    private const int UploadSeed = 20260904;
    private const long MaxWorkingSetGrowthBytes = 300L * 1024 * 1024;

    private readonly ITestOutputHelper _output;
    private long _peakBeforeBytes;
    private PspsFactory _factory = null!;
    private HttpClient _client = null!;
    private string _uploadSha256Hex = "";

    public LargeTransferTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        // Captured before the factory (and its Kestrel listener, SQLite index, etc.) starts, so the assertion
        // below measures growth caused by the transfer itself rather than by process/server startup.
        _peakBeforeBytes = Process.GetCurrentProcess().PeakWorkingSet64;

        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true).ConfigureAwait(false);
        _client = _factory.CreateClient();
        _client.Timeout = TimeSpan.FromMinutes(10);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();

        // The 1 GiB file lives under `<DataDir>/partitions/local-1/ps-ps/vol/big.bin`; PspsFactory.DisposeAsync
        // deletes DataDir recursively, so no separate cleanup of the big file is needed here.
        await _factory.DisposeAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task Uploads_and_downloads_a_1_GiB_file_within_the_memory_budget()
    {
        var ct = TestContext.Current.CancellationToken;

        var uploadElapsed = await UploadAsync(ct);
        var (downloadElapsed, downloadSha256Hex) = await DownloadAndVerifyAsync(ct);

        downloadSha256Hex.Should().Be(_uploadSha256Hex, "the downloaded bytes must hash to the same SHA-256 as what was uploaded");

        var peakAfterBytes = Process.GetCurrentProcess().PeakWorkingSet64;
        var growthBytes = peakAfterBytes - _peakBeforeBytes;
        var growthMiB = growthBytes / (1024.0 * 1024.0);

        const double bytesPerMiB = 1024.0 * 1024.0;
        var uploadMiBPerSecond = FileSizeBytes / bytesPerMiB / uploadElapsed.TotalSeconds;
        var downloadMiBPerSecond = FileSizeBytes / bytesPerMiB / downloadElapsed.TotalSeconds;

        _output.WriteLine($"peak working set before: {_peakBeforeBytes:N0} bytes ({_peakBeforeBytes / bytesPerMiB:F1} MiB)");
        _output.WriteLine($"peak working set after:  {peakAfterBytes:N0} bytes ({peakAfterBytes / bytesPerMiB:F1} MiB)");
        _output.WriteLine($"growth: {growthBytes:N0} bytes ({growthMiB:F1} MiB)");
        _output.WriteLine($"upload:   {uploadElapsed.TotalSeconds:F2} s ({uploadMiBPerSecond:F1} MiB/s)");
        _output.WriteLine($"download: {downloadElapsed.TotalSeconds:F2} s ({downloadMiBPerSecond:F1} MiB/s)");

        growthBytes.Should().BeLessThan(MaxWorkingSetGrowthBytes, "peak working set must not grow by 300 MiB or more across the whole transfer");
    }

    private async Task<TimeSpan> UploadAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        using var source = new SeededRandomStream(UploadSeed, FileSizeBytes);
        using var hashingSource = new HashingStream(source);
        using var content = new StreamContent(hashingSource);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = FileSizeBytes;

        using var response = await _client.PutAsync(HttpExtensions.ContentUri("/vol/big.bin"), content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        stopwatch.Stop();

        _uploadSha256Hex = hashingSource.Sha256Hex;
        var reportedSha256Hex = response.Headers.GetValues("X-Psps-Sha256").Single();
        reportedSha256Hex.Should().Be(_uploadSha256Hex, "the server's reported hash must match the bytes actually forwarded (DS §6.2)");

        return stopwatch.Elapsed;
    }

    private async Task<(TimeSpan Elapsed, string Sha256Hex)> DownloadAndVerifyAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/big.bin"));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentLength.Should().Be(FileSizeBytes);

        var sha256Hex = await HashResponseBodyAsync(response, ct).ConfigureAwait(false);
        stopwatch.Stop();

        return (stopwatch.Elapsed, sha256Hex);
    }

    private static async Task<string> HashResponseBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[DownloadChunkBytes];

        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer.AsSpan(0, read));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>A read-only, non-seekable stream of <paramref name="length"/> pseudo-random bytes generated on
    /// the fly from a seeded <see cref="Random"/> — the 1 GiB payload is never materialised as a single buffer
    /// (CLAUDE.md "never buffer a whole file in memory or on disk").</summary>
    private sealed class SeededRandomStream(int seed, long length) : Stream
    {
        private readonly Random _random = new(seed);
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length { get; } = length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, remaining);
            _random.NextBytes(buffer[..toRead]);
            _position += toRead;
            return toRead;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
            // Read-only generator: nothing to flush.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
