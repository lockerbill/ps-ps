using System.Net;
using System.Net.Http.Json;
using Amazon.S3;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Psps.Core.Domain;
using Psps.Index;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>M12 Task 6c (FS §15, DS §4, ADR-0035): a write that waits out the index's busy timeout and still
/// finds the write lock taken is a retryable <c>503</c> — <c>IndexBusy</c> on REST, <c>SlowDown</c> on S3 —
/// never a <c>500</c>, and it changes nothing. The lock is held by a raw connection to the server's own
/// <c>psps.db</c> inside an open <c>BEGIN IMMEDIATE</c>, for longer than the busy timeout; each request
/// therefore takes that long to answer.</summary>
public sealed class IndexBusyTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_rest_write_that_cannot_get_the_index_lock_is_a_retryable_503_IndexBusy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        HttpResponseMessage response;
        await using (var holder = await HoldWriteLockAsync(ct))
        {
            response = await client.PostAsJsonAsync("/v1/folders", new { path = "/busy-vol/blocked" }, ct);
        }

        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Header("Retry-After").Should().Be("1");
            var envelope = await Envelope.ReadAsync(response, ct);
            envelope.Code.Should().Be("IndexBusy");
            envelope.Details!.Value.GetProperty("retryable").GetBoolean().Should().BeTrue();
        }

        // Nothing was written, and the same request goes through once the lock is free.
        using (var stat = await client.GetAsync(HttpExtensions.StatUri("/busy-vol/blocked"), ct))
        {
            stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var retried = await client.PostAsJsonAsync("/v1/folders", new { path = "/busy-vol/blocked" }, ct);
        retried.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task An_s3_write_that_cannot_get_the_index_lock_is_SlowDown()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(_factory, accessKeyId, secret);

        AmazonS3Exception? refused;
        await using (var holder = await HoldWriteLockAsync(ct))
        {
            var put = () => s3.PutBucketAsync("busy-bucket", ct);
            refused = (await put.Should().ThrowAsync<AmazonS3Exception>()).Which;
        }

        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        refused.ErrorCode.Should().Be("SlowDown");

        (await s3.PutBucketAsync("busy-bucket", ct)).HttpStatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Opens a connection and takes the write lock: <c>BeginTransaction()</c> is <c>BEGIN IMMEDIATE</c>.
    /// Disposing it rolls the transaction back, so the connection never goes back to the pool mid-transaction.</summary>
    private async Task<SqliteConnection> HoldWriteLockAsync(CancellationToken ct)
    {
        var connection = await IndexInitializer.OpenConnectionAsync(_factory.DataDir, ct);
        _ = connection.BeginTransaction();
        return connection;
    }
}
