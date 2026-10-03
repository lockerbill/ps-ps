using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

// Not a whole using: Psps.Core.Abstractions.Storage.ByteRange would collide with Amazon.S3.Model.ByteRange,
// which the range tests here use.
using StorageUnavailableException = Psps.Core.Abstractions.Storage.StorageUnavailableException;

namespace Psps.Server.Tests.S3;

/// <summary>The S3 object surface (FS §14.1–14.3) through the AWS SDK for .NET: put, get, head, copy and
/// delete, with metadata, ranges, conditionals and checksums. Everything written here is visible through
/// <c>GET /v1/files</c> as an ordinary file, which is the whole point — the S3 API is a second door onto the
/// same namespace, not a store of its own.</summary>
public sealed class S3ObjectTests : IAsyncLifetime
{
    private const string Bucket = "objects";

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);
        await _s3.PutBucketAsync(Bucket, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    // ---------------------------------------------------------------- PutObject / HeadObject

    /// <summary>The headline case: a real-sized body, a content type, user metadata and rclone's mtime, all
    /// of it readable again through HEAD and through the REST stat of the very same node.</summary>
    [Fact]
    public async Task PutObject_stores_the_bytes_the_metadata_and_the_mtime()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(5 * 1024 * 1024);

        var put = await PutAsync("big.bin", body, request =>
        {
            request.ContentType = "image/jpeg";
            request.Metadata.Add("foo", "bar");
            request.Metadata.Add("mtime", "1700000000");
        });

        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        put.ETag.Should().Be($"\"{Md5Hex(body)}\"");

        var head = await _s3.GetObjectMetadataAsync(Bucket, "big.bin", ct);
        head.ETag.Should().Be($"\"{Md5Hex(body)}\"");
        head.ContentLength.Should().Be(body.Length);
        head.Headers.ContentType.Should().Be("image/jpeg");
        head.Metadata["x-amz-meta-foo"].Should().Be("bar");
        head.Metadata["x-amz-meta-mtime"].Should().Be("1700000000");
        head.LastModified!.Value.ToUniversalTime()
            .Should().Be(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc));

        var stat = await StatAsync("/objects/big.bin", ct);
        stat.GetProperty("kind").GetString().Should().Be("file");
        stat.GetProperty("size").GetInt64().Should().Be(body.Length);
        stat.GetProperty("modifiedAt").GetDateTimeOffset()
            .Should().Be(new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero));
    }

    /// <summary>The SDK's own default: <c>STREAMING-UNSIGNED-PAYLOAD-TRAILER</c> with a CRC-32 trailer. The
    /// assertion that matters is that the stored bytes are the payload and not the chunk framing.</summary>
    [Fact]
    public async Task PutObject_with_the_sdk_default_checksum_behaviour_stores_the_payload_not_the_framing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var trailing = S3TestClient.Create(_factory, _accessKeyId, _secret, trailers: true);
        var body = RandomBytes(200 * 1024);

        var put = await trailing.PutObjectAsync(
            new PutObjectRequest { BucketName = Bucket, Key = "trailered.bin", InputStream = new MemoryStream(body) },
            ct);
        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        using var rest = _factory.CreateClient();
        (await rest.GetBytesAsync("/objects/trailered.bin", ct)).Should().Equal(body);
    }

    [Fact]
    public async Task PutObject_with_a_sha256_checksum_is_verified_and_reflected()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "checksummed"u8.ToArray();

        var put = await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = Bucket,
                Key = "summed.bin",
                InputStream = new MemoryStream(body),
                ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
            },
            ct);
        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var head = await _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = Bucket, Key = "summed.bin", ChecksumMode = ChecksumMode.ENABLED },
            ct);

        var stat = await StatAsync("/objects/summed.bin", ct);
        var sha256 = stat.GetProperty("sha256").GetString()!;
        head.ChecksumSHA256.Should().Be(Convert.ToBase64String(Convert.FromHexString(sha256)));
    }

    [Fact]
    public async Task PutObject_with_a_wrong_sha256_checksum_is_BadDigest()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "wrong-sha"u8.ToArray();
        var wrong = Convert.ToBase64String(SHA256.HashData("something else"u8.ToArray()));

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/badsha.bin", body, ("x-amz-checksum-sha256", wrong));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response, ct)).Should().Be("BadDigest");
        await AssertAbsentAsync("/objects/badsha.bin", ct);
    }

    /// <summary>The MD5 is verified against the bytes as they arrive, BEFORE the commit, so a mismatch
    /// never creates anything and never has anything to undo.</summary>
    [Fact]
    public async Task PutObject_with_a_wrong_content_md5_is_BadDigest_and_leaves_no_object()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "wrong-md5"u8.ToArray();
        var wrong = Convert.ToBase64String(MD5.HashData("something else"u8.ToArray()));

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/badmd5.bin", body, ("Content-MD5", wrong));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response, ct)).Should().Be("BadDigest");
        await AssertAbsentAsync("/objects/badmd5.bin", ct);
    }

    /// <summary>C1: the same rejection over an object that already exists. The client is told its request
    /// changed nothing, so nothing may have changed — the previous content has to still be readable, byte
    /// for byte, with its own ETag.</summary>
    [Fact]
    public async Task PutObject_with_a_wrong_content_md5_over_an_existing_object_leaves_it_intact()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = "the content the client thought it was protecting"u8.ToArray();
        var put = await PutAsync("keepme.bin", original);

        var wrong = Convert.ToBase64String(MD5.HashData("something else"u8.ToArray()));
        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/keepme.bin", "replacement"u8.ToArray(), ("Content-MD5", wrong));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response, ct)).Should().Be("BadDigest");

        using var got = await _s3.GetObjectAsync(Bucket, "keepme.bin", ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        buffer.ToArray().Should().Equal(original);
        got.ETag.Should().Be(put.ETag);
    }

    [Fact]
    public async Task PutObject_with_a_matching_content_md5_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "right-md5"u8.ToArray();

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut(
            "/objects/goodmd5.bin", body, ("Content-MD5", Convert.ToBase64String(MD5.HashData(body))));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>S3's default content type is <c>binary/octet-stream</c>, not the <c>application/</c> spelling
    /// the REST surface uses — a client comparing what it uploaded with what it reads back would see the
    /// difference. The SDK always sends a type of its own, so this needs a hand-signed request.</summary>
    [Fact]
    public async Task An_object_written_with_no_content_type_reads_back_as_binary_octet_stream()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/untyped.bin", "no type"u8.ToArray());
        using var written = await raw.SendAsync(request, ct);
        written.StatusCode.Should().Be(HttpStatusCode.OK);

        var head = await _s3.GetObjectMetadataAsync(Bucket, "untyped.bin", ct);
        head.Headers.ContentType.Should().Be("binary/octet-stream");
    }

    /// <summary>A body whose length nobody declared is 411 before anything else happens — including before
    /// the key's trailing slash is looked at. Reading it as a folder marker would create the folder and
    /// silently discard whatever the client was streaming.</summary>
    [Fact]
    public async Task A_lengthless_put_of_a_folder_marker_is_MissingContentLength()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var response = await SendLengthlessPutAsync(raw, "/objects/no-length/", ct);

        response.StatusCode.Should().Be(HttpStatusCode.LengthRequired);
        (await ErrorCodeAsync(response, ct)).Should().Be("MissingContentLength");
        await AssertAbsentAsync("/objects/no-length", ct);
    }

    /// <summary>And 411 before the bucket is looked up, so a client that forgot the header is told what is
    /// actually wrong with its request rather than being sent to create a bucket it already has.</summary>
    [Fact]
    public async Task A_lengthless_put_into_a_missing_bucket_is_MissingContentLength()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var response = await SendLengthlessPutAsync(raw, "/no-such-bucket/a.bin", ct);

        response.StatusCode.Should().Be(HttpStatusCode.LengthRequired);
        (await ErrorCodeAsync(response, ct)).Should().Be("MissingContentLength");
    }

    /// <summary>S3's conditional write: <c>If-None-Match: *</c> means "create it only if it is not there",
    /// which Core spells <c>FailIfExists</c>.</summary>
    [Fact]
    public async Task If_none_match_star_on_a_key_that_exists_is_PreconditionFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = "first writer wins"u8.ToArray();
        await PutAsync("only-once.bin", body);

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/only-once.bin", body, ("If-None-Match", "*"));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await ErrorCodeAsync(response, ct)).Should().Be("PreconditionFailed");
    }

    [Fact]
    public async Task If_none_match_star_on_a_key_that_is_free_writes_it()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var request = SignedPut("/objects/first-time.bin", "new"u8.ToArray(), ("If-None-Match", "*"));
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PutObject_of_a_key_ending_in_a_slash_creates_a_folder()
    {
        var ct = TestContext.Current.CancellationToken;

        var put = await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = Bucket, Key = "folder/", InputStream = new MemoryStream([]) },
            ct);

        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        (await StatAsync("/objects/folder", ct)).GetProperty("kind").GetString().Should().Be("folder");
    }

    [Fact]
    public async Task A_psps_partition_metadata_key_places_the_object()
    {
        var ct = TestContext.Current.CancellationToken;
        await _factory.AddLocalFsPartitionAsync("local-2");

        await PutAsync("placed.bin", RandomBytes(2048), request => request.Metadata.Add("psps-partition", "local-2"));

        var stat = await StatAsync("/objects/placed.bin", ct);
        stat.GetProperty("partition").GetProperty("name").GetString().Should().Be("local-2");
    }

    /// <summary>The placement hint is ours, not the client's: it is stored, but echoing it back would have a
    /// sync tool copy it onto every object it writes next.</summary>
    [Fact]
    public async Task A_psps_prefixed_metadata_key_is_never_echoed()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("hinted.bin", RandomBytes(64), request =>
        {
            request.Metadata.Add("psps-partition", "local-1");
            request.Metadata.Add("visible", "yes");
        });

        var head = await _s3.GetObjectMetadataAsync(Bucket, "hinted.bin", ct);

        head.Metadata["x-amz-meta-visible"].Should().Be("yes");
        head.Metadata.Keys.Should().NotContain("x-amz-meta-psps-partition");
    }

    [Fact]
    public async Task PutObject_into_a_bucket_that_does_not_exist_is_NoSuchBucket()
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = "absent", Key = "a.bin", InputStream = new MemoryStream([1]) },
            ct));

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        error.ErrorCode.Should().Be("NoSuchBucket");

        // The volume must not have been created on the way to creating the key's parents.
        using var rest = _factory.CreateClient();
        using var stat = await rest.GetAsync(HttpExtensions.StatUri("/absent"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>The control for the tampered case below: the same builder, untouched, must produce an upload
    /// the server accepts — otherwise a 403 there would prove nothing.</summary>
    [Fact]
    public async Task A_signed_chunk_body_is_decoded_and_stored()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        var (request, body) = S3ChunkedRequest.Valid(_factory, "/objects/signed-chunks.bin", _accessKeyId, _secret);
        using (request)
        {
            using var response = await raw.SendAsync(request, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var rest = _factory.CreateClient();
        (await rest.GetBytesAsync("/objects/signed-chunks.bin", ct)).Should().Equal(body);
    }

    /// <summary>Task 4 could pin the two halves of this (the mapper's code, and the router's log-and-abort)
    /// but not the whole: no handler read a body. A tampered data chunk fails inside
    /// <c>UploadService.PutAsync</c>, before any response header is written, so the client gets a real 403
    /// and nothing is committed.</summary>
    [Fact]
    public async Task A_signed_chunk_body_with_a_tampered_chunk_is_SignatureDoesNotMatch_and_stores_nothing()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var request = S3ChunkedRequest.Tampered(_factory, "/objects/chunked.bin", _accessKeyId, _secret);

        using var response = await raw.SendAsync(request, ct);

        // Unconditionally: the failure is raised while UploadService.PutAsync is reading the body, long
        // before a response header is written, so the client must get a real 403 XML body and never a reset.
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response, ct)).Should().Be("SignatureDoesNotMatch");

        await AssertAbsentAsync("/objects/chunked.bin", ct);
    }

    // ---------------------------------------------------------------- GetObject

    [Fact]
    public async Task GetObject_returns_the_bytes_and_honours_ranges()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(4096);
        await PutAsync("ranged.bin", body);

        using var full = await _s3.GetObjectAsync(Bucket, "ranged.bin", ct);
        (await ReadAllAsync(full, ct)).Should().Equal(body);

        using var middle = await _s3.GetObjectAsync(
            new GetObjectRequest { BucketName = Bucket, Key = "ranged.bin", ByteRange = new ByteRange(100, 199) }, ct);
        middle.HttpStatusCode.Should().Be(HttpStatusCode.PartialContent);
        middle.ContentRange.Should().Be($"bytes 100-199/{body.Length}");
        (await ReadAllAsync(middle, ct)).Should().Equal(body[100..200]);

        using var suffix = await _s3.GetObjectAsync(
            new GetObjectRequest { BucketName = Bucket, Key = "ranged.bin", ByteRange = new ByteRange("bytes=-10") }, ct);
        (await ReadAllAsync(suffix, ct)).Should().Equal(body[^10..]);
    }

    [Fact]
    public async Task A_range_beyond_the_object_is_InvalidRange()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("short.bin", RandomBytes(128));

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.GetObjectAsync(
            new GetObjectRequest { BucketName = Bucket, Key = "short.bin", ByteRange = new ByteRange("bytes=999999999-") },
            ct));

        error.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        error.ErrorCode.Should().Be("InvalidRange");
    }

    [Fact]
    public async Task Conditional_reads_answer_304_and_412()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(512);
        await PutAsync("conditional.bin", body, request => request.Metadata.Add("mtime", "1700000000"));
        var etag = $"\"{Md5Hex(body)}\"";

        using var raw = _factory.CreateClient(token: "");

        using var notModified = await SendSignedAsync(raw, HttpMethod.Get, "/objects/conditional.bin", ct, ("If-None-Match", etag));
        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);

        using var failed = await SendSignedAsync(raw, HttpMethod.Get, "/objects/conditional.bin", ct, ("If-Match", "\"nope\""));
        failed.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await ErrorCodeAsync(failed, ct)).Should().Be("PreconditionFailed");

        var after = new DateTimeOffset(2023, 11, 14, 22, 20, 0, TimeSpan.Zero).ToString("R", CultureInfo.InvariantCulture);
        using var stale = await SendSignedAsync(raw, HttpMethod.Get, "/objects/conditional.bin", ct, ("If-Modified-Since", after));
        stale.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task HeadObject_of_a_folder_marker_is_200_with_no_content()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = Bucket, Key = "marked/", InputStream = new MemoryStream([]) }, ct);

        var head = await _s3.GetObjectMetadataAsync(Bucket, "marked/", ct);

        head.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        head.ContentLength.Should().Be(0);
    }

    [Fact]
    public async Task HeadObject_of_a_missing_key_is_404_with_no_body()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var response = await SendSignedAsync(raw, HttpMethod.Head, "/objects/nothing.bin", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetObject_of_a_missing_key_is_NoSuchKey_and_of_a_missing_bucket_is_NoSuchBucket()
    {
        var ct = TestContext.Current.CancellationToken;

        var missingKey = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => _s3.GetObjectAsync(Bucket, "gone.bin", ct));
        missingKey.ErrorCode.Should().Be("NoSuchKey");

        var missingBucket = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => _s3.GetObjectAsync("nowhere", "gone.bin", ct));
        missingBucket.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missingBucket.ErrorCode.Should().Be("NoSuchBucket");
    }

    /// <summary>A read that dies at the provider must not carry the headers of the read that did not happen.
    /// <c>S3ErrorWriter</c> only overwrites the status, the <c>Content-Type</c> and the
    /// <c>Content-Length</c>, so an <c>ETag</c>, a <c>Content-Range</c> or the object's whole metadata set
    /// written before <c>OpenAsync</c> would ride out on the 503 and tell the client the read succeeded.
    /// Its own factory: the faulty provider has to be registered before the host is built.</summary>
    [Fact]
    public async Task GetObject_from_a_down_partition_answers_503_with_none_of_the_object_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        const string PartitionName = "s3-faulty-read";

        // Reset first: the control registry is process-wide, and creating the partition runs a health check
        // and a root EnsureFolder through the very adapter this fact is about to break.
        FaultyAdapterControl.Reset(PartitionName);

        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.RegisterFaultyLocalFs = true;

            // Pin the scheduled sweep past the life of this fact, the way FallbackTests and HealthTests do:
            // a check landing mid-fact would move the partition to Unreachable on its own and the 503 would
            // then be the health gate's rather than the read's.
            o.ExtraConfig["Health:Interval"] = "12:00:00";
        });

        try
        {
            await factory.AddPartitionAsync(PartitionName, "localfs-faulty");
            var (keyId, secret) = await factory.CreateS3CredentialAsync(ApiScope.Rw);
            using var s3 = S3TestClient.Create(factory, keyId, secret);
            await s3.PutBucketAsync(Bucket, ct);

            var put = new PutObjectRequest
            {
                BucketName = Bucket,
                Key = "unreadable.bin",
                InputStream = new MemoryStream(RandomBytes(4096)),
            };
            put.Metadata.Add("psps-partition", PartitionName);
            put.Metadata.Add("foo", "bar");
            await s3.PutObjectAsync(put, ct);

            FaultyAdapterControl.For(PartitionName).FaultInjector = (op, _) =>
                string.Equals(op, FaultyAdapter.OpRead, StringComparison.Ordinal)
                    ? new StorageUnavailableException("localfs-faulty", "the account is not reachable")
                    : null;

            using var raw = factory.CreateClient(token: "");

            // A ranged GET, so that Content-Range is among the headers that must not appear either.
            using var request = S3TestClient.Signed(factory, HttpMethod.Get, "/objects/unreadable.bin", keyId, secret);
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-99");
            using var response = await raw.SendAsync(request, ct);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ErrorCodeAsync(response, ct)).Should().Be("ServiceUnavailable");

            response.Headers.ETag.Should().BeNull();
            response.Headers.AcceptRanges.Should().BeEmpty();
            response.Headers.Should().NotContain(
                h => h.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase),
                "the object's metadata is part of a successful read and of nothing else");
            response.Content.Headers.ContentRange.Should().BeNull();
            response.Content.Headers.LastModified.Should().BeNull();
        }
        finally
        {
            FaultyAdapterControl.Reset(PartitionName);
        }
    }

    /// <summary>Presigned download links carry the name and type a browser should save the file under.</summary>
    [Fact]
    public async Task The_response_header_overrides_are_honoured()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("overridden.bin", RandomBytes(32), request => request.ContentType = "text/plain");

        using var raw = _factory.CreateClient(token: "");
        var target = "/objects/overridden.bin?response-content-type=application%2Fpdf" +
            "&response-content-disposition=attachment%3B%20filename%3D%22a.pdf%22";
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, target, _accessKeyId, _secret);
        using var response = await raw.SendAsync(request, ct);

        response.Content.Headers.ContentType!.ToString().Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition!.ToString().Should().Contain("a.pdf");
    }

    // ---------------------------------------------------------------- CopyObject

    [Fact]
    public async Task CopyObject_copies_the_bytes_and_the_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(1024);
        await PutAsync("copy-src.bin", body, request =>
        {
            request.ContentType = "image/png";
            request.Metadata.Add("foo", "bar");
        });

        var copy = await _s3.CopyObjectAsync(Bucket, "copy-src.bin", Bucket, "copy-dst.bin", ct);
        copy.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        copy.ETag.Should().Be($"\"{Md5Hex(body)}\"");

        var head = await _s3.GetObjectMetadataAsync(Bucket, "copy-dst.bin", ct);
        head.Headers.ContentType.Should().Be("image/png");
        head.Metadata["x-amz-meta-foo"].Should().Be("bar");

        using var rest = _factory.CreateClient();
        (await rest.GetBytesAsync("/objects/copy-dst.bin", ct)).Should().Equal(body);
    }

    [Fact]
    public async Task CopyObject_with_REPLACE_takes_only_the_new_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("replace-src.bin", RandomBytes(256), request =>
        {
            request.ContentType = "image/png";
            request.Metadata.Add("old", "1");
        });

        var request = new CopyObjectRequest
        {
            SourceBucket = Bucket,
            SourceKey = "replace-src.bin",
            DestinationBucket = Bucket,
            DestinationKey = "replace-dst.bin",
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = "text/csv",
        };
        request.Metadata.Add("new", "2");
        await _s3.CopyObjectAsync(request, ct);

        var head = await _s3.GetObjectMetadataAsync(Bucket, "replace-dst.bin", ct);
        head.Headers.ContentType.Should().Be("text/csv");
        head.Metadata["x-amz-meta-new"].Should().Be("2");
        head.Metadata.Keys.Should().NotContain("x-amz-meta-old");
    }

    [Fact]
    public async Task CopyObject_across_buckets_works()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync("elsewhere", ct);
        var body = RandomBytes(777);
        await PutAsync("cross.bin", body);

        await _s3.CopyObjectAsync(Bucket, "cross.bin", "elsewhere", "landed.bin", ct);

        using var rest = _factory.CreateClient();
        (await rest.GetBytesAsync("/elsewhere/landed.bin", ct)).Should().Equal(body);
    }

    [Fact]
    public async Task A_copy_source_condition_that_does_not_hold_is_PreconditionFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("cond-src.bin", RandomBytes(64));

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = "cond-src.bin",
                DestinationBucket = Bucket,
                DestinationKey = "cond-dst.bin",
                ETagToMatch = "\"nope\"",
            },
            ct));

        error.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        error.ErrorCode.Should().Be("PreconditionFailed");
    }

    /// <summary>There is no versioning (FS §14.3), so a copy source may name no version but <c>null</c>:
    /// copying the current bytes for any other id would silently copy the wrong thing.</summary>
    [Fact]
    public async Task CopyObject_of_a_source_version_other_than_null_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("version-src.bin", RandomBytes(64));

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = "version-src.bin",
                SourceVersionId = "3HL4kqtJlcpXroDTDmJ",
                DestinationBucket = Bucket,
                DestinationKey = "version-dst.bin",
            },
            ct));

        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidArgument");
    }

    [Fact]
    public async Task Copying_an_object_onto_itself_without_REPLACE_is_InvalidRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("self.bin", RandomBytes(64));

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => _s3.CopyObjectAsync(Bucket, "self.bin", Bucket, "self.bin", ct));

        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidRequest");
    }

    /// <summary>The legal self-copy: <c>REPLACE</c> makes it a metadata edit, which is how every S3 tool
    /// changes a content type in place.</summary>
    [Fact]
    public async Task Copying_an_object_onto_itself_with_REPLACE_rewrites_its_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(300);
        await PutAsync("self-replace.bin", body, request => request.Metadata.Add("old", "1"));

        var request = new CopyObjectRequest
        {
            SourceBucket = Bucket,
            SourceKey = "self-replace.bin",
            DestinationBucket = Bucket,
            DestinationKey = "self-replace.bin",
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = "application/json",
        };
        await _s3.CopyObjectAsync(request, ct);

        var head = await _s3.GetObjectMetadataAsync(Bucket, "self-replace.bin", ct);
        head.Headers.ContentType.Should().Be("application/json");
        head.Metadata.Keys.Should().NotContain("x-amz-meta-old");

        using var rest = _factory.CreateClient();
        (await rest.GetBytesAsync("/objects/self-replace.bin", ct)).Should().Equal(body);
    }

    /// <summary>There is no versioning, so a copy source may name no version but <c>null</c>; any other id
    /// asks for content psps does not hold, and copying the current bytes instead would copy the wrong
    /// thing. The same parser serves <c>UploadPartCopy</c>.</summary>
    [Fact]
    public async Task A_copy_source_version_other_than_null_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("versioned-src.bin", RandomBytes(64));

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = "versioned-src.bin",
                SourceVersionId = "3HL4kqtJlcpXroDTDmJ",
                DestinationBucket = Bucket,
                DestinationKey = "versioned-dst.bin",
            },
            ct));

        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidArgument");

        var copied = await _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = "versioned-src.bin",
                SourceVersionId = "null",
                DestinationBucket = Bucket,
                DestinationKey = "versioned-dst.bin",
            },
            ct);
        copied.HttpStatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Copying_from_a_key_that_is_not_there_is_NoSuchKey()
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => _s3.CopyObjectAsync(Bucket, "no-source.bin", Bucket, "dst.bin", ct));

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        error.ErrorCode.Should().Be("NoSuchKey");
    }

    /// <summary>ADR-0034: a source whose BUCKET is not there is <c>NoSuchBucket</c>, naming the source
    /// bucket, as AWS answers it; the destination bucket exists, so nothing about the request's own target
    /// is wrong.</summary>
    [Fact]
    public async Task CopyObject_from_a_missing_source_bucket_is_NoSuchBucket()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient(token: "");

        using var response = await SendSignedAsync(
            client,
            HttpMethod.Put,
            $"/{Bucket}/from-nowhere.bin",
            ct,
            ("x-amz-copy-source", "/no-such-source-bucket/some/key.bin"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadAsStringAsync(ct);
        body.Should().Contain("<Code>NoSuchBucket</Code>");
        body.Should().Contain("<Resource>/no-such-source-bucket</Resource>");
        await AssertAbsentAsync($"/{Bucket}/from-nowhere.bin", ct);
    }

    // ---------------------------------------------------------------- DeleteObject(s)

    [Fact]
    public async Task DeleteObject_removes_the_object_and_a_second_delete_still_succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("doomed.bin", RandomBytes(64));

        var first = await _s3.DeleteObjectAsync(Bucket, "doomed.bin", ct);
        first.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertAbsentAsync("/objects/doomed.bin", ct);

        var second = await _s3.DeleteObjectAsync(Bucket, "doomed.bin", ct);
        second.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task DeleteObjects_reports_every_key_including_one_that_was_not_there()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("batch-1.bin", RandomBytes(32));

        var result = await _s3.DeleteObjectsAsync(
            new DeleteObjectsRequest
            {
                BucketName = Bucket,
                Objects = [new KeyVersion { Key = "batch-1.bin" }, new KeyVersion { Key = "batch-missing.bin" }],
            },
            ct);

        result.DeletedObjects.Select(d => d.Key)
            .Should().BeEquivalentTo(["batch-1.bin", "batch-missing.bin"]);
        result.DeleteErrors.Should().BeNullOrEmpty();
        await AssertAbsentAsync("/objects/batch-1.bin", ct);
    }

    [Fact]
    public async Task DeleteObjects_in_quiet_mode_lists_nothing_when_everything_worked()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("quiet-1.bin", RandomBytes(32));

        var result = await _s3.DeleteObjectsAsync(
            new DeleteObjectsRequest
            {
                BucketName = Bucket,
                Objects = [new KeyVersion { Key = "quiet-1.bin" }],
                Quiet = true,
            },
            ct);

        result.DeletedObjects.Should().BeNullOrEmpty();
        result.DeleteErrors.Should().BeNullOrEmpty();
    }

    /// <summary>FS §7, §14.3: an S3 delete is an ordinary ps-ps delete, so the content goes to the trash
    /// rather than to the provider's delete call. The S3 surface has no way to say otherwise — only
    /// <c>DELETE /v1/files?permanent=true</c> with an admin key skips the trash.</summary>
    [Fact]
    public async Task DeleteObject_puts_the_content_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(96);
        await PutAsync("trashed/one.bin", body);

        (await _s3.DeleteObjectAsync(Bucket, "trashed/one.bin", ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertAbsentAsync("/objects/trashed/one.bin", ct);

        var entries = await TrashUnderAsync("/objects/trashed/", ct);
        entries.Should().ContainSingle();
        entries[0].GetProperty("originalPath").GetString().Should().Be("/objects/trashed/one.bin");
        entries[0].GetProperty("reason").GetString().Should().Be("delete");
        entries[0].GetProperty("size").GetInt64().Should().Be(body.Length);
    }

    [Fact]
    public async Task DeleteObjects_puts_every_key_it_actually_deleted_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("trashed-batch/a.bin", RandomBytes(32));
        await PutAsync("trashed-batch/b.bin", RandomBytes(32));

        var result = await _s3.DeleteObjectsAsync(
            new DeleteObjectsRequest
            {
                BucketName = Bucket,
                Objects =
                [
                    new KeyVersion { Key = "trashed-batch/a.bin" },
                    new KeyVersion { Key = "trashed-batch/b.bin" },
                    new KeyVersion { Key = "trashed-batch/never-there.bin" },
                ],
            },
            ct);

        result.DeleteErrors.Should().BeNullOrEmpty();

        var entries = await TrashUnderAsync("/objects/trashed-batch/", ct);
        entries.Select(e => e.GetProperty("originalPath").GetString())
            .Should().BeEquivalentTo(["/objects/trashed-batch/a.bin", "/objects/trashed-batch/b.bin"]);
        entries.Select(e => e.GetProperty("reason").GetString()).Should().AllBe("delete");
    }

    /// <summary>FS §7: an S3 overwrite is crash-safe because the previous content is trashed BEFORE the new
    /// object commits — the trash row is how you can tell it happened at all.</summary>
    [Fact]
    public async Task PutObject_over_an_existing_key_puts_the_previous_content_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = RandomBytes(48);
        var second = RandomBytes(64);
        await PutAsync("trashed-overwrite/a.bin", first);
        await PutAsync("trashed-overwrite/a.bin", second);

        using var got = await _s3.GetObjectAsync(Bucket, "trashed-overwrite/a.bin", ct);
        (await ReadAllAsync(got, ct)).Should().Equal(second);

        var entries = await TrashUnderAsync("/objects/trashed-overwrite/", ct);
        entries.Should().ContainSingle();
        entries[0].GetProperty("reason").GetString().Should().Be("overwrite");
        entries[0].GetProperty("originalPath").GetString().Should().Be("/objects/trashed-overwrite/a.bin");
        entries[0].GetProperty("size").GetInt64().Should().Be(first.Length);
    }

    [Fact]
    public async Task DeleteObjects_with_more_than_a_thousand_keys_is_MalformedXML()
    {
        var ct = TestContext.Current.CancellationToken;

        var xml = new StringBuilder("<Delete>");
        for (var i = 0; i <= 1000; i++)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<Object><Key>k{i}</Key></Object>");
        }

        xml.Append("</Delete>");
        var body = Encoding.UTF8.GetBytes(xml.ToString());

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Post,
            "/objects?delete",
            _accessKeyId,
            _secret,
            payloadHash: Convert.ToHexStringLower(SHA256.HashData(body)));
        request.Content = new ByteArrayContent(body);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response, ct)).Should().Be("MalformedXML");
    }

    /// <summary>The other bound on the delete document: a body under the key limit but over the reader's
    /// character limit is refused by the reader itself, so one enormous key can never be buffered whole.
    /// </summary>
    [Fact]
    public async Task DeleteObjects_with_a_document_over_a_mebibyte_is_MalformedXML()
    {
        var ct = TestContext.Current.CancellationToken;

        var body = Encoding.UTF8.GetBytes(
            $"<Delete><Object><Key>{new string('k', 2 * 1024 * 1024)}</Key></Object></Delete>");

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Post,
            "/objects?delete",
            _accessKeyId,
            _secret,
            payloadHash: Convert.ToHexStringLower(SHA256.HashData(body)));
        request.Content = new ByteArrayContent(body);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response, ct)).Should().Be("MalformedXML");
    }

    /// <summary>FS §14.1: a folder is the object <c>"&lt;key&gt;/"</c>, and its bare key names nothing. It
    /// matters because rclone probes a remote path with HEAD to decide file-versus-directory — a 200 on the
    /// bare key made it read a whole directory as one empty file, and <c>rclone delete ps:bucket/dir</c>
    /// then silently deleted nothing.</summary>
    [Fact]
    public async Task A_folder_is_readable_by_its_marker_key_and_not_by_its_bare_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("shelf/book.bin", RandomBytes(32));

        using var raw = _factory.CreateClient(token: "");

        using var bareHead = await SendSignedAsync(raw, HttpMethod.Head, "/objects/shelf", ct);
        bareHead.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // A HEAD carries no body, so the code itself is asserted on the GET of the same key.
        using var bareGet = await SendSignedAsync(raw, HttpMethod.Get, "/objects/shelf", ct);
        bareGet.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(bareGet, ct)).Should().Be("NoSuchKey");

        using var marker = await SendSignedAsync(raw, HttpMethod.Head, "/objects/shelf/", ct);
        marker.StatusCode.Should().Be(HttpStatusCode.OK);
        marker.Content.Headers.ContentLength.Should().Be(0);
    }

    /// <summary>I3, the converse of the rule above: <c>"&lt;key&gt;/"</c> names the folder marker and
    /// nothing else, so the marker spelling of a FILE names no object either. Both directions have to be
    /// refused or the rule is only half a rule — a key that appears in no listing and cannot be deleted
    /// could still be read and copied.</summary>
    [Fact]
    public async Task A_file_is_not_readable_by_a_marker_key_and_cannot_be_copied_from_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("plain.bin", RandomBytes(24));

        using var raw = _factory.CreateClient(token: "");

        using var markerHead = await SendSignedAsync(raw, HttpMethod.Head, "/objects/plain.bin/", ct);
        markerHead.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var markerGet = await SendSignedAsync(raw, HttpMethod.Get, "/objects/plain.bin/", ct);
        markerGet.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(markerGet, ct)).Should().Be("NoSuchKey");

        var copy = () => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = "plain.bin/",
                DestinationBucket = Bucket,
                DestinationKey = "copied-from-marker.bin",
            },
            ct);
        (await copy.Should().ThrowAsync<AmazonS3Exception>()).Which.ErrorCode.Should().Be("NoSuchKey");

        // The real key still reads, and the folder marker of a real folder still reads (above).
        using var plain = await SendSignedAsync(raw, HttpMethod.Get, "/objects/plain.bin", ct);
        plain.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The digest psps holds is the whole object's, so a 206 must not carry it: a client that asked
    /// for the checksum validates what it received against it and fails. aws-cli downloads anything over
    /// 8 MiB in ranges, which made <c>aws s3 cp</c> of a large object impossible.</summary>
    [Fact]
    public async Task The_checksum_header_is_on_a_whole_read_and_never_on_a_ranged_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(4096);
        await PutAsync("checksummed.bin", body);

        using var raw = _factory.CreateClient(token: "");

        using var whole = await SendSignedAsync(
            raw, HttpMethod.Get, "/objects/checksummed.bin", ct, ("x-amz-checksum-mode", "ENABLED"));
        whole.StatusCode.Should().Be(HttpStatusCode.OK);
        HeaderValue(whole, "x-amz-checksum-sha256")
            .Should().Be(Convert.ToBase64String(SHA256.HashData(body)));

        using var ranged = await SendSignedAsync(
            raw,
            HttpMethod.Get,
            "/objects/checksummed.bin",
            ct,
            ("x-amz-checksum-mode", "ENABLED"),
            ("Range", "bytes=0-1023"));
        ranged.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        HeaderValue(ranged, "x-amz-checksum-sha256").Should().BeNull();
    }

    /// <summary>On S3 a directory marker is an ordinary object: deleting it says nothing about the keys
    /// under the prefix, and the prefix goes on existing while they do. Without that, <c>aws s3 rb
    /// --force</c> — which deletes every listed key, markers included — could never empty a bucket.</summary>
    [Fact]
    public async Task Deleting_a_folder_marker_leaves_the_keys_under_it_and_removes_an_empty_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("crate/inner/thing.bin", RandomBytes(16));

        var occupied = await _s3.DeleteObjectAsync(Bucket, "crate/", ct);
        occupied.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StatAsync("/objects/crate/inner/thing.bin", ct)).GetProperty("kind").GetString().Should().Be("file");
        (await StatAsync("/objects/crate", ct)).GetProperty("kind").GetString().Should().Be("folder");

        // A bare key that names a folder is not an object either: nothing to delete, and nothing deleted.
        (await _s3.DeleteObjectAsync(Bucket, "crate", ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StatAsync("/objects/crate", ct)).GetProperty("kind").GetString().Should().Be("folder");

        // Once the folder is empty its marker delete removes it.
        await _s3.DeleteObjectAsync(Bucket, "crate/inner/thing.bin", ct);
        (await _s3.DeleteObjectAsync(Bucket, "crate/inner/", ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertAbsentAsync("/objects/crate/inner", ct);

        // And a marker for a prefix that was never there is a silent success, like any missing key.
        (await _s3.DeleteObjectAsync(Bucket, "never-there/", ct)).HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A response header wherever HttpClient filed it — a custom header on a response with content
    /// can land on either collection.</summary>
    private static string? HeaderValue(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values) ||
            response.Content.Headers.TryGetValues(name, out values))
        {
            return values.FirstOrDefault();
        }

        return null;
    }


    private Task<PutObjectResponse> PutAsync(string key, byte[] body, Action<PutObjectRequest>? configure = null)
    {
        var request = new PutObjectRequest
        {
            BucketName = Bucket,
            Key = key,
            InputStream = new MemoryStream(body),
        };
        configure?.Invoke(request);

        return _s3.PutObjectAsync(request, TestContext.Current.CancellationToken);
    }

    private HttpRequestMessage SignedPut(string target, byte[] body, params (string Name, string Value)[] headers)
    {
        var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Put,
            target,
            _accessKeyId,
            _secret,
            payloadHash: Convert.ToHexStringLower(SHA256.HashData(body)));

        request.Content = new ByteArrayContent(body);
        foreach (var (name, value) in headers)
        {
            if (!request.Content.Headers.TryAddWithoutValidation(name, value))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return request;
    }

    /// <summary>A signed PUT that declares no length at all: <c>Transfer-Encoding: chunked</c> is what
    /// HttpClient sends for a content of unknown length, which is exactly the shape the 411 guards.</summary>
    private async Task<HttpResponseMessage> SendLengthlessPutAsync(
        HttpClient client,
        string target,
        CancellationToken ct)
    {
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Put, target, _accessKeyId, _secret, payloadHash: S3TestClient.EmptySha256);

        request.Content = new StreamContent(new MemoryStream([]));
        request.Headers.TransferEncodingChunked = true;

        return await client.SendAsync(request, ct);
    }

    private async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpMethod method,
        string target,
        CancellationToken ct,
        params (string Name, string Value)[] headers)
    {
        using var request = S3TestClient.Signed(_factory, method, target, _accessKeyId, _secret);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, ct);
    }

    private async Task<JsonElement> StatAsync(string path, CancellationToken ct)
    {
        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync(HttpExtensions.StatUri(path), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    /// <summary>The trash entries whose original path was under <paramref name="prefix"/>, read back through
    /// the REST surface (FS §7) — the S3 API has no trash of its own.</summary>
    private async Task<List<JsonElement>> TrashUnderAsync(string prefix, CancellationToken ct)
    {
        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync("/v1/trash?limit=100&pathPrefix=" + Uri.EscapeDataString(prefix), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.JsonAsync(ct)).GetProperty("items").EnumerateArray()];
    }

    private async Task AssertAbsentAsync(string path, CancellationToken ct)
    {
        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync(HttpExtensions.StatUri(path), ct);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        var start = body.IndexOf("<Code>", StringComparison.Ordinal);
        var end = body.IndexOf("</Code>", StringComparison.Ordinal);
        return start < 0 || end < 0 ? null : body[(start + "<Code>".Length)..end];
    }

    private static async Task<byte[]> ReadAllAsync(GetObjectResponse response, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string Md5Hex(byte[] content) => Convert.ToHexStringLower(MD5.HashData(content));
}
