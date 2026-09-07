using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Psps.Adapters.Contract.S3;
using Psps.Cli;
using Psps.Core.Hashing;
using Psps.Core.Ids;
using Psps.Index;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>M4's milestone acceptance: one real S3 partition (MinIO, via Testcontainers) alongside two
/// LocalFs ones, exercised through the real server.
///
/// <para>The first fact is the mixed-provider placement and fallback story — the upload lands on MinIO,
/// the object appears on the bucket at the mirrored key, and when the bucket itself disappears the very
/// next upload falls back to a LocalFs partition (FS §5.4 step 6) while MinIO's health row records the
/// provider failure. The second is FS §20 scenario 4's transport on a real S3 backend: a 12 MiB
/// <c>cp</c> goes up as a resumable upload in three parts and lands as a genuine S3 multipart object.</para>
///
/// <para>Both skip when Docker is unavailable (unless <c>PSPS_REQUIRE_DOCKER=1</c>, where the fixture
/// fails instead). The class joins the "minio" collection, so it never runs at the same time as another
/// class using the same bucket — which is what makes the deliberate delete-the-bucket window below safe.
/// xUnit builds a new instance of this class per fact, so each fact gets a factory, an index and a
/// partition set of its own; only the MinIO container and its bucket are shared.</para></summary>
[Collection("minio")]
public sealed class MixedProvidersTests(MinioFixture fixture) : IAsyncLifetime
{
    private const long MinioCapacity = 10L * 1024 * 1024 * 1024; // 10 GiB
    private const long LocalCapacity = 100L * 1024 * 1024;       // 100 MiB
    private const long PartSize = 5L * 1024 * 1024;              // 5 MiB — S3's minimum non-final part size
    private const long SingleShotMaxBytes = 1L * 1024 * 1024;    // 1 MiB
    private const long MultipartFileSize = 12L * 1024 * 1024;    // 12 MiB -> parts of 5 + 5 + 2 MiB

    private const string RootPrefix = "ps-ps/";

    private PspsFactory _factory = null!;
    private string _workDir = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.CreateDefaultPartition = false;

            // Zero headroom on every partition created below. The default is max(512 MiB, 2 %), which a
            // 100 MiB LocalFs partition could never clear — it would have negative free space and be
            // rejected outright, so there would be nothing for the fallback to fall back TO.
            o.ExtraConfig["Placement:DefaultHeadroomBytes"] = "0";
            o.ExtraConfig["Placement:DefaultHeadroomPercent"] = "0";

            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture);
            o.ExtraConfig["Upload:SingleShotMaxBytes"] = SingleShotMaxBytes.ToString(CultureInfo.InvariantCulture);

            // Nothing here waits on a sweep, and the delete-the-bucket window must not have one land in
            // the middle of it: the only health checks in these facts are the ones the upload path asks
            // for by name (UploadPreparer.RecordFailureAsync -> HealthCheckTrigger).
            o.ExtraConfig["Health:Interval"] = "12:00:00";
        });

        _workDir = Path.Combine(Path.GetTempPath(), "psps-tests", "m4-mixed-" + Ulid.NewString());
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
    public async Task Placement_lands_on_minio_and_falls_back_to_localfs_when_the_bucket_disappears()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var ct = TestContext.Current.CancellationToken;
        await AddPartitionsAsync();

        using var client = _factory.CreateClient();

        // --- 1. Placement: the S3 partition is the first candidate, so the upload lands there. ---
        var f1 = TestData.RandomBytes(1024 * 1024, seed: 40601);
        using (var put = await client.PutContentAsync("/vol/f1.bin", f1, ct: ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
            put.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("minio");
        }

        var stat = await StatAsync(client, "/vol/f1.bin", ct);
        stat.GetProperty("partition").GetProperty("name").GetString().Should().Be("minio");

        // Stored as-is, mirroring the virtual tree under the partition root (ADR-0002/ADR-0009): the raw
        // client — never the adapter under test — must find the object at exactly that key.
        const string F1Key = RootPrefix + "vol/f1.bin";
        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, F1Key, ct);
        head.ContentLength.Should().Be(f1.Length);

        var minioId = (await GetPartitionAsync(client, "minio", ct)).GetProperty("id").GetString()!;

        // --- 2. A provider fault: the bucket itself goes away underneath the running server. ---
        var bucketDeleted = false;
        try
        {
            await EmptyRootPrefixAsync(ct);
            await fixture.RawClient.DeleteBucketAsync(MinioFixture.Bucket, ct);
            bucketDeleted = true;

            // Prepare (EnsureFolderAsync) is the first provider call of the upload and it now fails with
            // NoSuchBucket -> StorageUnavailableException, which UploadPreparer treats as a fallback
            // candidate: nothing of the body has been read yet, so the next candidate takes it.
            var f2 = TestData.RandomBytes(1024 * 1024, seed: 40602);
            using (var put = await client.PutContentAsync("/vol/f2.bin", f2, ct: ct))
            {
                put.StatusCode.Should().Be(HttpStatusCode.Created, "the upload must survive the S3 partition being broken");
                put.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which
                    .Should().BeOneOf("local-a", "local-b");
            }

            var f2Stat = await StatAsync(client, "/vol/f2.bin", ct);
            f2Stat.GetProperty("partition").GetProperty("name").GetString().Should().BeOneOf("local-a", "local-b");

            // What M2's fallback path records (UploadPreparer.RecordFailureAsync ->
            // IPartitionRepository.RecordHealthAsync): the partition is marked unhealthy with the
            // provider's message, and — because a StorageUnavailableException is neither a quota nor an
            // auth failure — no capacity shrink and no auth_failure flag. The state stays `active`: only
            // three consecutive FAILED HEALTH CHECKS trip HealthService's breaker to `unreachable`, and
            // this upload asked for exactly one out-of-band check.
            var broken = await GetPartitionAsync(client, "minio", ct);
            broken.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();
            broken.GetProperty("health").GetProperty("error").GetString().Should().NotBeNullOrEmpty();
            broken.GetProperty("health").GetProperty("authFailure").GetBoolean().Should().BeFalse();
            broken.GetProperty("capacityShrunkBytes").ValueKind.Should().Be(JsonValueKind.Null);
            broken.GetProperty("reservedBytes").GetInt64().Should().Be(0);
            broken.GetProperty("state").GetString().Should().Be("active");

            // --- 3. Reading the file that IS on the broken partition fails, and says so as a provider
            // problem the caller may retry, not as a 404. ---
            using var download = await client.GetAsync(HttpExtensions.ContentUri("/vol/f1.bin"), ct);
            download.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var envelope = await Envelope.ReadAsync(download, ct);
            envelope.Code.Should().Be("ProviderError");
        }
        finally
        {
            if (bucketDeleted)
            {
                await fixture.RawClient.PutBucketAsync(MinioFixture.Bucket, ct);
            }
        }

        // --- 4. Recovery: the bucket is back and the object is back at the key the index still points at,
        // so the same download works again. Touching the partition (a no-op PATCH of its own priority)
        // re-keys AdapterRegistry's cache entry, which is what a real operator's "fix it and try again"
        // does and what hands the partition a pipeline whose circuit is not carrying the outage. ---
        using (var body = new MemoryStream(f1))
        {
            await fixture.RawClient.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = MinioFixture.Bucket,
                    Key = F1Key,
                    InputStream = body,
                    AutoCloseStream = false,
                    DisableDefaultChecksumValidation = true,
                },
                ct);
        }

        using (var patch = await client.PatchAsJsonAsync(
            $"/v1/partitions/{minioId}",
            new { priority = 10 },
            Psps.Server.Api.Json.PspsJsonOptions.Web,
            ct))
        {
            patch.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var recovered = await client.GetBytesAsync("/vol/f1.bin", ct);
        recovered.Should().Equal(f1, "the index still points at the object, and the object is back where it points");

        using var health = await client.PostAsync($"/v1/partitions/{minioId}/health", null, ct);
        health.StatusCode.Should().Be(HttpStatusCode.OK);
        (await health.JsonAsync(ct)).GetProperty("health").GetProperty("ok").GetBoolean()
            .Should().BeTrue("the bucket is back, so the next check clears the failure");
    }

    [Fact]
    public async Task Cp_of_a_12_MiB_file_onto_minio_is_a_real_multipart_object_with_the_right_sha256()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var ct = TestContext.Current.CancellationToken;
        await AddPartitionsAsync();

        var localFile = Path.Combine(_workDir, "multipart.bin");
        var (expectedSha256, expectedMd5) = await WriteRandomFileAsync(localFile, MultipartFileSize, seed: 40603, ct);

        // The single-shot threshold is entirely client-side (FS §17), so the CLI is told it explicitly;
        // the server's own Upload:SingleShotMaxBytes is pinned to the same 1 MiB in InitializeAsync.
        var cli = new CliRunner(_factory);
        var run = await cli.RunAsync(ct, "cp", "--single-shot-max", "1MiB", localFile, "ps:/vol/multipart.bin");
        run.Exit.Should().Be(ExitCodes.Ok, run.Err);

        using var client = _factory.CreateClient();
        var stat = await StatAsync(client, "/vol/multipart.bin", ct);
        stat.GetProperty("partition").GetProperty("name").GetString().Should().Be("minio");
        stat.GetProperty("size").GetInt64().Should().Be(MultipartFileSize);
        stat.GetProperty("sha256").GetString().Should().Be(
            expectedSha256,
            "the parts are forwarded and hashed strictly in order (DS §6.2), so the stored SHA-256 is the file's");

        // 12 MiB at Upload:PartSize = 5 MiB is three parts, and FS §6.4 gives a multi-part object the S3
        // composite ETag "<md5-of-the-part-md5s>-<partCount>" — so the recorded ETag ends in "-3", which no
        // single-shot upload could ever produce. This is the fact that says the resumable path really did
        // send three parts and that they were hashed in order (DS §6.2).
        stat.GetProperty("etag").GetString()!.Trim('"')
            .Should().EndWith("-3", "three parts of 5 + 5 + 2 MiB went up the resumable path onto S3");

        // On the bucket itself the object is 12 MiB at the mirrored key, but its ETag is the plain MD5 of
        // the whole content, not the composite: the commit seam moves the temp object into place and a
        // 12 MiB move is a single server-side CopyObject (S3Adapter.CopyAsync only splits above
        // S3Limits.SingleRequestMax = 5 GiB), which rewrites the object as one part.
        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, RootPrefix + "vol/multipart.bin", ct);
        head.ContentLength.Should().Be(MultipartFileSize);
        head.ETag.Trim('"').Should().Be(
            expectedMd5,
            "the commit-seam CopyObject collapses the multipart object into a single part, so the live ETag is the whole content's MD5");

        // And that rewrite is exactly what `provider_hash` has to follow (ruling (i)): the adapter reports
        // the CopyObject response's own ETag back as a TransferResult and the committer writes it to the
        // blob row, so the value M8's scrub will compare against StatAsync already matches the live object.
        // `etag` is the client-visible value from completion (FS §6.4) and the move does not touch it — the
        // two deliberately disagree, and this is what pins that split down.
        var (providerHash, providerHashKind, storedETag) = await ReadBlobHashesAsync("/vol/multipart.bin", ct);
        providerHashKind.Should().Be("md5", "the commit-seam CopyObject left a single-part object behind");
        providerHash.Should().Be(head.ETag.Trim('"'));
        storedETag!.Trim('"').Should().EndWith("-3", "the client-visible ETag stays what completion recorded");
    }

    /// <summary>Reads the blob row behind a path straight out of the index: `provider_hash` and
    /// `provider_hash_kind` are internal scrub state and no API surface returns them (secrets aside, the
    /// REST stat is the client's view, not the scrub's). WAL mode makes a second reader safe.</summary>
    private async Task<(string? ProviderHash, string? ProviderHashKind, string? ETag)> ReadBlobHashesAsync(
        string path,
        CancellationToken ct)
    {
        var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(_factory.DataDir));
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    "SELECT b.provider_hash, b.provider_hash_kind, b.etag FROM blobs b " +
                    "JOIN nodes n ON n.blob_id = b.id WHERE n.path = $path";
                command.Parameters.AddWithValue("$path", path);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    (await reader.ReadAsync(ct).ConfigureAwait(false)).Should().BeTrue($"'{path}' must have a blob row");
                    return (
                        reader.IsDBNull(0) ? null : reader.GetString(0),
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2));
                }
            }
        }
    }

    /// <summary>One S3 partition and two LocalFs ones. Placement's default policy orders candidates by free
    /// space descending, then priority descending, then name (<c>PlacementEngine.Order</c>), and with the
    /// headroom pinned to zero the S3 partition's 10 GiB dwarfs the two 100 MiB LocalFs ones — so MinIO is
    /// the first choice on free space alone. Its explicit priority 10 only pins that down if the two ever
    /// tie.</summary>
    private async Task AddPartitionsAsync()
    {
        await _factory.AddS3PartitionAsync("minio", fixture.Config(MinioCapacity), priority: 10);
        await _factory.AddLocalFsPartitionAsync("local-a", LocalCapacity);
        await _factory.AddLocalFsPartitionAsync("local-b", LocalCapacity);
    }

    /// <summary>Deletes every object the server (or a previous class in this collection) wrote under the
    /// partition root, so <c>DeleteBucket</c> — which S3 refuses on a non-empty bucket — can succeed.</summary>
    private async Task EmptyRootPrefixAsync(CancellationToken ct)
    {
        string? continuationToken = null;

        do
        {
            var listed = await fixture.RawClient.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = MinioFixture.Bucket,
                    ContinuationToken = continuationToken,
                },
                ct);

            foreach (var s3Object in listed.S3Objects ?? [])
            {
                await fixture.RawClient.DeleteObjectAsync(MinioFixture.Bucket, s3Object.Key, ct);
            }

            continuationToken = listed.IsTruncated == true ? listed.NextContinuationToken : null;
        }
        while (continuationToken is not null);
    }

    private static async Task<JsonElement> StatAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    private static async Task<JsonElement> GetPartitionAsync(HttpClient client, string name, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    /// <summary>Streams pseudo-random bytes to disk while hashing them incrementally — never a whole file in
    /// memory (CLAUDE.md) — and returns the SHA-256 the server must end up recording plus the MD5 of the
    /// whole content, which is what the object's ETag on the bucket ends up being.</summary>
    private static async Task<(string Sha256, string Md5)> WriteRandomFileAsync(string path, long length, int seed, CancellationToken ct)
    {
        const int BufferSize = 1024 * 1024;
        var random = new Random(seed);
        var buffer = new byte[BufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var md5 = new IncrementalMd5();

        var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            var remaining = length;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(BufferSize, remaining);
                random.NextBytes(buffer.AsSpan(0, chunk));
                await file.WriteAsync(buffer.AsMemory(0, chunk), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, chunk);
                md5.Append(buffer.AsSpan(0, chunk));
                remaining -= chunk;
            }
        }

        return (Convert.ToHexStringLower(hash.GetHashAndReset()), Convert.ToHexStringLower(md5.Finish()));
    }
}
