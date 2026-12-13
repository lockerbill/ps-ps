using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Psps.Core.Domain;
using Psps.Index;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>M12 Task 6c (DS §4, ADR-0035): a busy index waits instead of failing. Sixteen S3 deletes at once —
/// what <c>aws s3 rm --recursive</c> or <c>rb --force</c> sends — used to draw, in about 2% of runs, a
/// <c>500</c> whose cause was SQLite's "database is locked" (or "unable to delete/modify user-function due to
/// active statements") raised while a pooled connection was opened or closed under shared-cache table locks.
/// Nothing here is deduplicated: every object has its own blob, so the only thing the deletes contend on is
/// the index itself. Every round is a fresh server, because a freshly started one — its pool still filling,
/// its startup jobs still running — is where the failure showed.
///
/// <para>The client sends no SDK retries, so a 500 reaches the assertion on its first appearance. The one
/// answer that is retried is <c>503 SlowDown</c>, and only from a delete that actually waited out the index's
/// busy timeout (ADR-0035: on a CPU-starved, fully parallel test run a write can): a SlowDown that comes back
/// sooner is a lock error raised without waiting — the old bug's signature — and fails like a 500 does. The
/// logs agree: a round with no such wait logs no <c>SqliteException</c> at all, and one with it logs only
/// busy ones.</para>
///
/// <para>Ten rounds run in the default gate, fifty under <c>Category=Perf</c>: the deterministic guard of the
/// connection settings is the Index <c>ConcurrencyTests</c> reader fact, so this end-to-end one only has to
/// keep the server path honest in the gate, and fifty fresh Kestrel hosts cost about 85 s there.</para></summary>
public sealed class S3ConcurrentDeleteLockTests
{
    private const int Objects = 16;
    private const string Bucket = "lock-vol";

    /// <summary>The index's busy timeout is 5 s (DS §4); a SlowDown from a write that waited it out takes at
    /// least about that long. Anything well under it did not wait.</summary>
    private static readonly TimeSpan WaitedOutBusyTimeout = TimeSpan.FromSeconds(4);

    [Fact]
    public Task Sixteen_concurrent_deletes_never_answer_500_in_ten_fresh_servers() =>
        RunRoundsAsync(10, TestContext.Current.CancellationToken);

    [Fact]
    [Trait("Category", "Perf")]
    public Task Sixteen_concurrent_deletes_never_answer_500_in_fifty_fresh_servers() =>
        RunRoundsAsync(50, TestContext.Current.CancellationToken);

    private static async Task RunRoundsAsync(int rounds, CancellationToken ct)
    {
        var failures = new List<string>();

        for (var round = 0; round < rounds; round++)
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
            var waitedOut = 0;
            var outcomes = await Task.WhenAll(keys.Select(key => DeleteAsync(s3, key, () => Interlocked.Increment(ref waitedOut), ct)));
            var failed = outcomes.OfType<string>().ToList();

            var sqlite = factory.Logs.ExceptionsSince(mark).Where(IsSqliteException).ToList();
            if (waitedOut == 0 ? sqlite.Count > 0 : sqlite.Any(e => !SqliteBusy.Is(e)))
            {
                failed.Add($"{sqlite.Count} SqliteException(s) logged with {waitedOut} delete(s) that waited out the busy timeout");
            }

            if (failed.Count > 0)
            {
                failures.Add($"round {round}: {string.Join("; ", failed)}{Environment.NewLine}{factory.Logs.TextSince(mark)}");
                continue;
            }

            (await s3.DeleteBucketAsync(Bucket, ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        failures.Should().BeEmpty();
    }

    private static bool IsSqliteException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Null when the delete answered 204; otherwise what it answered instead. A SlowDown from an
    /// attempt that waited out the busy timeout is retried (and counted through <paramref name="waitedOut"/>);
    /// a quicker one, and every other error, is returned as the failure it is.</summary>
    private static async Task<string?> DeleteAsync(AmazonS3Client s3, string key, Action waitedOut, CancellationToken ct)
    {
        try
        {
            var response = await S3TestClient.RetryOnSlowDownAsync(
                () => s3.DeleteObjectAsync(Bucket, key, ct),
                ct,
                accept: (_, took) =>
                {
                    if (took < WaitedOutBusyTimeout)
                    {
                        return false;
                    }

                    waitedOut();
                    return true;
                });

            return response.HttpStatusCode == HttpStatusCode.NoContent ? null : $"{key}: {(int)response.HttpStatusCode}";
        }
        catch (AmazonS3Exception ex)
        {
            return $"{key}: {(int)ex.StatusCode} {ex.ErrorCode}";
        }
    }
}
