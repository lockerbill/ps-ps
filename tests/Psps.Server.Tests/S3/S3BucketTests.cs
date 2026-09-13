using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>The S3 bucket surface (FS §14.1–14.3) driven through the AWS SDK for .NET, which is the
/// compatibility bar M5 is judged against: a bucket is a top-level folder, and the same volume is visible
/// through <c>GET /v1/files</c>.</summary>
public sealed class S3BucketTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, accessKeyId, secret);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task ListBuckets_on_a_fresh_server_is_empty()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListBucketsAsync(ct);

        // The SDK leaves the list null rather than empty when <Buckets/> has no children.
        response.Buckets.Should().BeNullOrEmpty();
        response.Owner.DisplayName.Should().Be("psps");
    }

    [Fact]
    public async Task PutBucket_creates_a_volume_that_the_rest_api_sees_as_a_folder()
    {
        var ct = TestContext.Current.CancellationToken;

        var put = await _s3.PutBucketAsync("photos", ct);
        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync(HttpExtensions.StatUri("/photos"), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        json.GetProperty("kind").GetString().Should().Be("folder");

        var listed = await _s3.ListBucketsAsync(ct);
        listed.Buckets.Should().ContainSingle(b => b.BucketName == "photos");
        listed.Buckets[0].CreationDate.Should().NotBeNull();
    }

    [Fact]
    public async Task PutBucket_twice_is_BucketAlreadyExists()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("twice", ct);

        // BucketAlreadyExistsException, which the SDK derives from AmazonS3Exception for this code.
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.PutBucketAsync("twice", ct));

        error.StatusCode.Should().Be(HttpStatusCode.Conflict);
        error.ErrorCode.Should().Be("BucketAlreadyExists");
    }

    [Theory]
    [InlineData("Bad_Name")]
    [InlineData("v1")]
    public async Task PutBucket_with_a_name_the_rules_reject_is_InvalidBucketName(string bucket)
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.PutBucketAsync(bucket, ct));

        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidBucketName");
    }

    [Fact]
    public async Task GetBucketLocation_is_200_for_a_bucket_that_exists_and_404_NoSuchBucket_otherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("heads", ct);

        var location = await _s3.GetBucketLocationAsync("heads", ct);
        location.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var missing = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.GetBucketLocationAsync("nope", ct));
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.ErrorCode.Should().Be("NoSuchBucket");
    }

    /// <summary>HEAD has no body to carry an error code, so only the status distinguishes the two answers —
    /// which is exactly why the writer must not write a body for HEAD (FS §14.3).</summary>
    [Fact]
    public async Task HeadBucket_is_200_for_a_bucket_that_exists_and_404_otherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro, "head-bucket");
        await _s3.PutBucketAsync("headed", ct);

        using var raw = _factory.CreateClient(token: "");

        using var found = S3TestClient.Signed(_factory, HttpMethod.Head, "/headed", accessKeyId, secret);
        using var foundResponse = await raw.SendAsync(found, ct);
        foundResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await foundResponse.Content.ReadAsByteArrayAsync(ct)).Should().BeEmpty();

        using var missing = S3TestClient.Signed(_factory, HttpMethod.Head, "/absent", accessKeyId, secret);
        using var missingResponse = await raw.SendAsync(missing, ct);
        missingResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await missingResponse.Content.ReadAsByteArrayAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetBucketLocation_returns_the_empty_us_east_1_constraint()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("located", ct);

        var location = await _s3.GetBucketLocationAsync("located", ct);

        location.Location.Should().Be(S3Region.USEast1);
    }

    [Fact]
    public async Task DeleteBucket_removes_an_empty_bucket_and_refuses_a_full_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("empty-one", ct);
        await _s3.PutBucketAsync("full-one", ct);

        using var rest = _factory.CreateClient();
        using var upload = await rest.PutContentAsync("/full-one/a.txt", "hello"u8.ToArray(), ct: ct);
        upload.IsSuccessStatusCode.Should().BeTrue();

        var deleted = await _s3.DeleteBucketAsync("empty-one", ct);
        deleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.DeleteBucketAsync("full-one", ct));
        error.StatusCode.Should().Be(HttpStatusCode.Conflict);
        error.ErrorCode.Should().Be("BucketNotEmpty");
    }

    /// <summary>An empty bucket is not enough on its own (I-4): while a folder job holds a locked prefix
    /// anywhere under the volume, <c>rb</c> is refused rather than deleting the bucket out from under a job
    /// that would silently recreate it on its next folder <c>EnsureAsync</c>. The Core
    /// <c>JobConflictException</c> reads on the S3 surface as a retryable 409 <c>OperationAborted</c>, not as
    /// <c>BucketNotEmpty</c> — nothing is in the bucket; something is busy with it.</summary>
    [Fact]
    public async Task DeleteBucket_is_refused_while_a_job_locks_a_prefix_under_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        var handler = new TestJobHandler(TestJobHandler.TestKind) { Body = async (_, _) => await gate.Task };
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ConfigureServices = services => services.AddSingleton<IJobHandler>(handler);
        });

        var (accessKeyId, secret) = await factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(factory, accessKeyId, secret);
        await s3.PutBucketAsync("locked-bucket", ct);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobService>().EnqueueAsync(
                new EnqueueJob(TestJobHandler.TestKind, new { }, [], [VirtualPath.Parse("/locked-bucket/x")]),
                ct);
        }

        try
        {
            var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => s3.DeleteBucketAsync("locked-bucket", ct));
            error.StatusCode.Should().Be(HttpStatusCode.Conflict);
            error.ErrorCode.Should().Be("OperationAborted");
        }
        finally
        {
            gate.SetResult();
        }
    }

    /// <summary>"Empty" is measured in objects, not in nodes (FS §14.1). A client that uploads
    /// <c>tree/sub/a.txt</c> creates two folder nodes it never asked for and cannot delete — a marker delete
    /// leaves the prefix alone while keys are under it — so if those counted, no bucket a client had ever
    /// written to could be removed again. This is what <c>aws s3 rb --force</c> and <c>rclone purge</c> do:
    /// delete everything listed, then the bucket.</summary>
    [Fact]
    public async Task DeleteBucket_ignores_the_folder_nodes_an_upload_left_behind()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("emptied", ct);
        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "emptied",
                Key = "tree/sub/a.txt",
                InputStream = new MemoryStream("hello"u8.ToArray()),
            },
            ct);

        var stillFull = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.DeleteBucketAsync("emptied", ct));
        stillFull.ErrorCode.Should().Be("BucketNotEmpty");

        await _s3.DeleteObjectAsync("emptied", "tree/sub/a.txt", ct);

        // Only the two folder nodes are left, and they go with the volume.
        var deleted = await _s3.DeleteBucketAsync("emptied", ct);
        deleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);

        using var rest = _factory.CreateClient();
        using var gone = await rest.GetAsync(HttpExtensions.StatUri("/emptied"), ct);
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_s3_response_carries_the_request_id_and_server_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.PutBucketAsync("headers", ct);
        created.ResponseMetadata.RequestId.Should().NotBeNullOrEmpty();

        // Also on the anonymous error path, where nothing but the router itself has run.
        using var raw = _factory.CreateClient(token: "");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        using var response = await raw.SendAsync(request, ct);

        response.Headers.GetValues("x-amz-request-id").Should().ContainSingle();
        response.Headers.GetValues("x-amz-id-2").Should().ContainSingle();
        response.Headers.Server.ToString().Should().Be("psps", "Kestrel's own Server header must not survive");
        response.Headers.Date.Should().NotBeNull();
    }

    /// <summary>Virtual-hosted-style addressing (FS §14.1): with <c>s3.virtualHostBase</c> configured, the
    /// bucket comes off the host label and the whole path is the key. Its own factory, because the setting
    /// changes how every request on the server is addressed.</summary>
    [Fact]
    public async Task With_a_virtual_host_base_the_bucket_comes_from_the_host_label()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var hosted = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["S3:VirtualHostBase"] = "s3.example.com";
        });

        var (accessKeyId, secret) = await hosted.CreateS3CredentialAsync(ApiScope.Rw);
        using var raw = hosted.CreateClient(token: "");

        using var create = S3TestClient.Signed(
            hosted, HttpMethod.Put, "/", accessKeyId, secret, hostOverride: "album.s3.example.com");
        using var created = await raw.SendAsync(create, ct);
        created.StatusCode.Should().Be(HttpStatusCode.OK);

        using var rest = hosted.CreateClient();
        using var stat = await rest.GetAsync(HttpExtensions.StatUri("/album"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stat.JsonAsync(ct)).GetProperty("kind").GetString().Should().Be("folder");
    }

    [Fact]
    public async Task A_read_only_credential_cannot_create_a_bucket()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro);
        using var readOnly = S3TestClient.Create(_factory, accessKeyId, secret);

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => readOnly.PutBucketAsync("ro-cannot", ct));

        error.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        error.ErrorCode.Should().Be("AccessDenied");

        // The same credential may still read.
        var listed = await readOnly.ListBucketsAsync(ct);
        (listed.Buckets ?? []).Should().NotContain(b => b.BucketName == "ro-cannot");
    }
}
