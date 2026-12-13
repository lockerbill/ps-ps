using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Transfer;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Server.Tests;

namespace Psps.S3Conformance;

/// <summary>The last FS §14.4 client: the AWS SDK for .NET's high-level <see cref="TransferUtility"/>, the
/// uploader most .NET applications actually use. Unlike the other two it runs in this process, so it needs
/// no container — but it is the harshest of the three on the proxy, because four part requests are in flight
/// at once against a deliberately small part buffer (64 MiB), so parts arrive out of order and the buffer,
/// the in-order hashing (DS §6.2) and the <c>SlowDown</c> contract (DS §6.3) are all exercised.
///
/// <para>Running in-process also lets the peak working set be measured: 200 MiB moves through the server and
/// back without either side ever holding the object (CLAUDE.md's "never buffer a whole file").</para></summary>
[Trait("Category", "Conformance")]
[Collection(ConformanceCollection.Name)]
public sealed class TransferUtilityTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const long FileSize = 200L * 1024 * 1024;
    private const int PartSize = 8 * 1024 * 1024;
    private const long PartBufferBytes = 64L * 1024 * 1024;
    private const long PeakWorkingSetLimit = 300L * 1024 * 1024;
    private const string Bucket = "transfer";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _workDir = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["Upload:PartBufferBytes"] = PartBufferBytes.ToString(CultureInfo.InvariantCulture);
        });

        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);

        // The SDK's own defaults are left in place — retries included, because a 503 SlowDown is a normal,
        // retryable answer here (docs/s3-api.md §8) and a client that gives up on it would be the only thing
        // this test proved.
        _s3 = new AmazonS3Client(
            new BasicAWSCredentials(accessKeyId, secret),
            new AmazonS3Config
            {
                ServiceURL = _factory.BaseAddress,
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
                UseHttp = true,
                Timeout = TimeSpan.FromMinutes(10),
            });

        await _s3.PutBucketAsync(Bucket, TestContext.Current.CancellationToken);

        _workDir = Path.Combine(Path.GetTempPath(), "psps-conformance", Ulid.NewString());
        Directory.CreateDirectory(_workDir);
    }

    public async ValueTask DisposeAsync()
    {
        _s3?.Dispose();
        await _factory.DisposeAsync();

        try
        {
            if (Directory.Exists(_workDir))
            {
                Directory.Delete(_workDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task TransferUtility_round_trips_two_hundred_mebibytes_with_four_concurrent_parts()
    {
        var source = Path.Combine(_workDir, "upload.bin");
        var downloaded = Path.Combine(_workDir, "download.bin");
        ConformanceFixture.WriteDeterministic(source, FileSize, seed: 20250907);
        var expected = await Sha256Async(source);

        using var transfer = new TransferUtility(
            _s3,
            new TransferUtilityConfig { ConcurrentServiceRequests = 4, MinSizeBeforePartUpload = PartSize });

        var watch = Stopwatch.StartNew();
        await transfer.UploadAsync(new TransferUtilityUploadRequest
        {
            BucketName = Bucket,
            Key = "big/two-hundred-mib.bin",
            FilePath = source,
            PartSize = PartSize,
        },
        Ct);
        var uploaded = watch.Elapsed;

        watch.Restart();
        await transfer.DownloadAsync(new TransferUtilityDownloadRequest
        {
            BucketName = Bucket,
            Key = "big/two-hundred-mib.bin",
            FilePath = downloaded,
        },
        Ct);
        var downloadedIn = watch.Elapsed;

        (await Sha256Async(downloaded)).Should().Be(expected, "the object came back byte for byte");

        var metadata = await _s3.GetObjectMetadataAsync(Bucket, "big/two-hundred-mib.bin", Ct);
        metadata.ContentLength.Should().Be(FileSize);
        metadata.ETag.Trim('"').Should().EndWith(
            "-25",
            "200 MiB in 8 MiB parts is 25 parts, and the ETag says so");

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var peak = process.PeakWorkingSet64;
        output.WriteLine(
            $"upload {uploaded.TotalSeconds:F1}s, download {downloadedIn.TotalSeconds:F1}s, "
            + $"peak working set {peak / (1024.0 * 1024):F0} MiB");

        peak.Should().BeLessThan(
            PeakWorkingSetLimit,
            "nothing may buffer a whole file (DS §14 performance row); peak was {0} MiB",
            peak / (1024 * 1024));
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, Ct));
    }
}
