using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Testcontainers.Minio;

namespace Psps.Adapters.Contract.S3;

/// <summary>One MinIO container, shared by every S3-backed fact in the "minio" collection: starting a
/// container per test would dominate the suite's runtime, and the tests keep out of each other's way with
/// per-test key prefixes (<see cref="StorageAdapterContractTests.UniquePath"/>).
///
/// <para>When Docker is not available the fixture records a reason instead of failing, and the tests skip
/// with it — unless <c>PSPS_REQUIRE_DOCKER=1</c> (CI), where a missing Docker must be a failure.</para></summary>
public sealed class MinioFixture : IAsyncLifetime
{
    public const string Bucket = "psps-test";

    /// <summary>Pinned so a contract run is reproducible — and the same build the dev Compose profile runs
    /// (<c>deploy/docker-compose.yml</c>, <c>PSPS_DEV_MINIO_IMAGE</c>). Not <c>minio/minio</c>, the image
    /// Testcontainers.Minio defaults to: that repository can no longer be pulled from Docker Hub, so a fresh
    /// CI runner (where <c>PSPS_REQUIRE_DOCKER=1</c> turns a failed start into a failure) could not run a
    /// single MinIO-backed fact. <c>pgsty/minio</c> is a pinned rebuild of the same server, started with the
    /// same <c>server /data</c> command and root-credential variables the builder already uses.</summary>
    private const string Image = "pgsty/minio:RELEASE.2026-08-04T00-00-00Z";

    private MinioContainer? _container;

    /// <summary>Non-null when the MinIO-backed tests cannot run; they call <c>Assert.Skip</c> with it.</summary>
    public string? SkipReason { get; private set; }

    public string Endpoint { get; private set; } = "";

    public string AccessKey { get; private set; } = "";

    public string SecretKey { get; private set; } = "";

    /// <summary>A second client, used by the tests themselves to read raw objects and administer the
    /// bucket, so what they assert never depends on the adapter under test.</summary>
    public IAmazonS3 RawClient { get; private set; } = null!;

    public JsonObject Config(long capacityBytes) => new()
    {
        ["endpoint"] = Endpoint,
        ["region"] = "us-east-1",
        ["bucket"] = Bucket,
        ["accessKeyId"] = AccessKey,
        ["secretAccessKey"] = SecretKey,
        ["forcePathStyle"] = true,
        ["capacityBytes"] = capacityBytes,
    };

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new MinioBuilder(Image).Build();
            await _container.StartAsync();
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("PSPS_REQUIRE_DOCKER") != "1")
        {
            // The reference is KEPT, not dropped: StartAsync can fail after the builder has already created
            // a container, and only DisposeAsync removes it. Dropping it here would leak one per run on a
            // machine where Docker is reachable but flaky.
            SkipReason = $"Docker/MinIO unavailable: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}";
            return;
        }

        Endpoint = _container.GetConnectionString();
        AccessKey = _container.GetAccessKey();
        SecretKey = _container.GetSecretKey();

        RawClient = new AmazonS3Client(
            new BasicAWSCredentials(AccessKey, SecretKey),
            new AmazonS3Config
            {
                ServiceURL = Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
                UseHttp = Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });

        await RawClient.PutBucketAsync(Bucket);
    }

    public async ValueTask DisposeAsync()
    {
        RawClient?.Dispose();

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

[CollectionDefinition("minio")]
public sealed class MinioCollection : ICollectionFixture<MinioFixture>;
