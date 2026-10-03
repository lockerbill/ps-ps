using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>M12 Task 6b, end to end: what <c>aws s3 rb --force</c> does to a bucket holding a deduplicated
/// copy — delete every key at once, then the bucket. The copy is a dedup REFERENCE to the original's blob, so
/// one delete trashes the canonical holder (promoting the copy, DS §8.3 (a)) while the other trashes the copy
/// itself; before the per-blob serialisation the promotion could write the copy back as live and the bucket
/// answered <c>BucketNotEmpty</c>.
///
/// <para>The deletes really are concurrent, so which one wins is up to the scheduler; what is asserted is
/// the same for every interleaving: the bucket deletes, every key is in the trash, and no live object is left
/// in the bucket's folder on the provider. Several independent pairs go at once so one run exercises more
/// than one interleaving.</para></summary>
public sealed class S3DedupDeleteRaceTests : IAsyncLifetime
{
    private const string Bucket = "race-vol";
    private const int Pairs = 8;

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        // Retries on, as the aws CLI has them: sixteen requests at once on one SQLite index can draw a
        // transient 500 "database is locked" that predates this fact (seen at ae2d0e0 with no dedup at all).
        // What this fact is about — BucketNotEmpty — is a 409 and is never retried, so it still fails it.
        _s3 = S3TestClient.Create(_factory, accessKeyId, secret, maxErrorRetry: 3);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    private string BucketFolder => Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", Bucket);

    [Fact]
    public async Task Concurrent_S3_deletes_of_a_holder_and_its_dedup_copy_leave_the_bucket_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync(Bucket, ct);
        using var rest = _factory.CreateClient();

        var keys = new List<string>();
        for (var pair = 0; pair < Pairs; pair++)
        {
            var body = TestData.RandomBytes(64 * 1024, seed: 6600 + pair);
            var original = $"pair-{pair}/original.bin";
            var copy = $"pair-{pair}/copy.bin";

            foreach (var key in new[] { original, copy })
            {
                var put = await _s3.PutObjectAsync(
                    new PutObjectRequest { BucketName = Bucket, Key = key, InputStream = new MemoryStream(body) },
                    ct);
                put.HttpStatusCode.Should().Be(HttpStatusCode.OK);
            }

            // The second PUT of the same bytes is a reference to the first one's blob, not a second object.
            var originalStat = await StatAsync(rest, $"/{Bucket}/{original}", ct);
            var copyStat = await StatAsync(rest, $"/{Bucket}/{copy}", ct);
            originalStat.GetProperty("canonical").GetBoolean().Should().BeTrue();
            copyStat.GetProperty("canonical").GetBoolean().Should().BeFalse();
            copyStat.GetProperty("blobId").GetString().Should().Be(originalStat.GetProperty("blobId").GetString());

            keys.Add(original);
            keys.Add(copy);
        }

        // Every key at once, holder and copy of each pair side by side.
        var deletes = keys.Select(key => _s3.DeleteObjectAsync(Bucket, key, ct));
        foreach (var deleted in await Task.WhenAll(deletes))
        {
            deleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var bucketDeleted = await _s3.DeleteBucketAsync(Bucket, ct);
        bucketDeleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent, "every object in the bucket was deleted");

        // Every key went to the trash (FS §7), none was lost and none survived.
        var trashed = await TrashedPathsAsync(rest, $"/{Bucket}/", ct);
        trashed.Should().BeEquivalentTo(keys.Select(k => $"/{Bucket}/{k}"));

        // And the provider agrees: nothing is left at a live path; the objects sit in trash slots.
        var leftovers = Directory.Exists(BucketFolder)
            ? Directory.GetFiles(BucketFolder, "*", SearchOption.AllDirectories)
            : [];
        leftovers.Should().BeEmpty();
    }

    private static async Task<JsonElement> StatAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    private static async Task<List<string>> TrashedPathsAsync(HttpClient client, string pathPrefix, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/trash?limit=1000&pathPrefix=" + Uri.EscapeDataString(pathPrefix), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return
        [
            .. (await response.JsonAsync(ct)).GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("originalPath").GetString()!),
        ];
    }
}
