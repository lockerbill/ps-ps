using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>M12 Task 6c (DS §4, ADR-0035): a busy index waits instead of failing. Sixteen S3 deletes at once —
/// what <c>aws s3 rm --recursive</c> or <c>rb --force</c> sends — used to draw, in about 2% of runs, a
/// <c>500</c> whose cause was SQLite's "database is locked" (or "unable to delete/modify user-function due to
/// active statements") raised while a pooled connection was opened or closed under shared-cache table locks.
/// Nothing here is deduplicated: every object has its own blob, so the only thing the deletes contend on is
/// the index itself. Every round is a fresh server, because a freshly started one — its pool still filling,
/// its startup jobs still running — is where the failure showed. The client never retries, so every 5xx
/// reaches the assertion.</summary>
public sealed class S3ConcurrentDeleteLockTests
{
    private const int Objects = 16;
    private const int Rounds = 50;
    private const string Bucket = "lock-vol";

    [Fact]
    public async Task Sixteen_concurrent_deletes_never_answer_500_in_fifty_fresh_servers()
    {
        var ct = TestContext.Current.CancellationToken;
        var failures = new List<string>();

        for (var round = 0; round < Rounds; round++)
        {
            await using var factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
            var (accessKeyId, secret) = await factory.CreateS3CredentialAsync(ApiScope.Rw);
            using var s3 = S3TestClient.Create(factory, accessKeyId, secret);

            await s3.PutBucketAsync(Bucket, ct);
            var keys = Enumerable.Range(0, Objects).Select(i => $"dir-{i % 4}/object-{i}.bin").ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                await s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = keys[i],
                        InputStream = new MemoryStream(TestData.RandomBytes(4 * 1024, seed: 6700 + i)),
                    },
                    ct);
            }

            var mark = factory.Logs.Mark();
            var outcomes = await Task.WhenAll(keys.Select(key => DeleteAsync(s3, key, ct)));
            var failed = outcomes.OfType<string>().ToList();
            if (failed.Count > 0)
            {
                failures.Add($"round {round}: {string.Join("; ", failed)}\n{factory.Logs.TextSince(mark)}");
                continue;
            }

            (await s3.DeleteBucketAsync(Bucket, ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        failures.Should().BeEmpty();
    }

    /// <summary>Null when the delete answered 204; otherwise what it answered instead.</summary>
    private static async Task<string?> DeleteAsync(AmazonS3Client s3, string key, CancellationToken ct)
    {
        try
        {
            var response = await s3.DeleteObjectAsync(Bucket, key, ct);
            return response.HttpStatusCode == HttpStatusCode.NoContent ? null : $"{key}: {(int)response.HttpStatusCode}";
        }
        catch (AmazonS3Exception ex)
        {
            return $"{key}: {(int)ex.StatusCode} {ex.ErrorCode}";
        }
    }
}
