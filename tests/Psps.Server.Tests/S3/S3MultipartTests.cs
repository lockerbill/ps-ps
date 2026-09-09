using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Api.S3.Auth;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>S3 multipart uploads (FS §14.1, DS §6.2–6.3) through the AWS SDK: create, upload parts in any
/// order, list, complete and abort. Everything runs over the same <c>UploadSessionService</c> and the same
/// bounded part buffer the REST resumable uploads use, so an object assembled from S3 parts is an ordinary
/// file afterwards — with the composite ETag S3 clients expect.</summary>
public sealed class S3MultipartTests : IAsyncLifetime
{
    private const string Bucket = "multi";
    private const int MiB = 1024 * 1024;

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["Upload:PartBufferBytes"] = (64 * MiB).ToString(CultureInfo.InvariantCulture);
        });

        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);
        await _s3.PutBucketAsync(Bucket, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    // ---------------------------------------------------------------- (a) the SDK's own transfer manager

    /// <summary>The case every real client actually runs: <see cref="TransferUtility"/> splitting a 40 MiB
    /// body into eight 5 MiB parts and sending four at a time, so parts arrive out of order and the buffer
    /// does its job. The object that comes back must be byte-identical and carry an eight-part composite
    /// ETag, and the REST surface must agree about its SHA-256.</summary>
    [Fact]
    public async Task TransferUtility_uploads_a_40_MiB_object_in_concurrent_parts()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = RandomBytes(40 * MiB);

        using var transfer = new TransferUtility(_s3, new TransferUtilityConfig { ConcurrentServiceRequests = 4 });
        using var source = new MemoryStream(body, writable: false);
        await transfer.UploadAsync(
            new TransferUtilityUploadRequest
            {
                BucketName = Bucket,
                Key = "big.bin",
                InputStream = source,
                PartSize = 5 * MiB,
                ContentType = "application/octet-stream",
            },
            ct);

        var head = await _s3.GetObjectMetadataAsync(Bucket, "big.bin", ct);
        head.ETag.Should().EndWith("-8\"", "eight parts make an eight-part composite ETag");
        head.ContentLength.Should().Be(body.Length);

        using var got = await _s3.GetObjectAsync(Bucket, "big.bin", ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        buffer.ToArray().Should().Equal(body);

        var stat = await StatAsync("/multi/big.bin", ct);
        stat.GetProperty("sha256").GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(body)));
    }

    // ---------------------------------------------------------------- (b) the manual flow

    /// <summary>Create, three parts sent 3-1-2, list, complete. The listing must report every part with the
    /// ETag the client can verify locally, and the metadata the create carried must be on the finished
    /// object.</summary>
    [Fact]
    public async Task The_manual_flow_uploads_parts_out_of_order_lists_them_and_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] one = RandomBytes(5 * MiB);
        byte[] two = RandomBytes(5 * MiB);
        byte[] three = RandomBytes(MiB);

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = Bucket,
                Key = "manual.bin",
                ContentType = "image/jpeg",
                Metadata = { ["colour"] = "blue" },
            },
            ct);

        created.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        created.UploadId.Should().NotBeNullOrEmpty();

        var third = await UploadPartAsync(created.UploadId, "manual.bin", 3, three);
        var first = await UploadPartAsync(created.UploadId, "manual.bin", 1, one);
        var second = await UploadPartAsync(created.UploadId, "manual.bin", 2, two);

        first.ETag.Should().Be(Quoted(Md5Hex(one)));
        second.ETag.Should().Be(Quoted(Md5Hex(two)));
        third.ETag.Should().Be(Quoted(Md5Hex(three)));

        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "manual.bin", UploadId = created.UploadId }, ct);

        listed.Parts.Should().HaveCount(3);
        listed.Parts.Select(p => p.PartNumber).Should().Equal(1, 2, 3);
        listed.Parts.Select(p => p.ETag).Should().Equal(Quoted(Md5Hex(one)), Quoted(Md5Hex(two)), Quoted(Md5Hex(three)));
        listed.Parts.Select(p => p.Size).Should().Equal(one.Length, two.Length, three.Length);

        var completed = await CompleteAsync(created.UploadId, "manual.bin", [1, 2, 3], [first.ETag, second.ETag, third.ETag]);

        completed.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        completed.ETag.Should().EndWith("-3\"");

        var head = await _s3.GetObjectMetadataAsync(Bucket, "manual.bin", ct);
        head.ETag.Should().Be(completed.ETag);
        head.Headers.ContentType.Should().Be("image/jpeg");
        head.Metadata["x-amz-meta-colour"].Should().Be("blue");
        head.ContentLength.Should().Be(one.Length + two.Length + three.Length);
    }

    // ---------------------------------------------------------------- (c) a malformed complete

    /// <summary>Sent by hand rather than through the SDK: <c>CompleteMultipartUploadRequest</c> sorts its
    /// part list by part number before it marshals it, so an out-of-order list can only reach the server as
    /// a body we write ourselves.</summary>
    [Fact]
    public async Task Complete_with_parts_out_of_ascending_order_is_InvalidPartOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var (uploadId, key, etags) = await ThreeTinyPartsAsync("order.bin");

        var (status, body) = await CompleteRawAsync(
            uploadId, key, [(2, etags[1]), (1, etags[0]), (3, etags[2])], ct);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("<Code>InvalidPartOrder</Code>");

        // Refused before anything was assembled, so the session survives for a correct retry.
        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = key, UploadId = uploadId }, ct);
        listed.Parts.Should().HaveCount(3);
    }

    [Fact]
    public async Task Complete_with_a_wrong_etag_is_InvalidPart()
    {
        var (uploadId, key, etags) = await ThreeTinyPartsAsync("etag.bin");

        var act = () => CompleteAsync(
            uploadId, key, [1, 2, 3], [etags[0], Quoted(Md5Hex("something else"u8.ToArray())), etags[2]]);

        await ShouldFailAsync(act, HttpStatusCode.BadRequest, "InvalidPart");
    }

    [Fact]
    public async Task Complete_with_a_part_number_missing_is_InvalidPart()
    {
        var (uploadId, key, etags) = await ThreeTinyPartsAsync("gap.bin");

        var act = () => CompleteAsync(uploadId, key, [1, 3], [etags[0], etags[2]]);

        await ShouldFailAsync(act, HttpStatusCode.BadRequest, "InvalidPart");

        // The session is still there, so the client can send a correct list instead of starting again.
        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = key, UploadId = uploadId },
            TestContext.Current.CancellationToken);
        listed.Parts.Should().HaveCount(3);
    }

    /// <summary>Kestrel puts no limit on the body, so the reader has to: a single enormous <c>&lt;ETag&gt;</c>
    /// must never become an unbounded string, however few parts the document claims to list.</summary>
    [Fact]
    public async Task A_complete_body_over_the_document_limit_is_MalformedXML()
    {
        var ct = TestContext.Current.CancellationToken;
        var (uploadId, key, _) = await ThreeTinyPartsAsync("huge-xml.bin");

        var xml = "<CompleteMultipartUpload><Part><PartNumber>1</PartNumber><ETag>" +
            new string('a', 2 * MiB) + "</ETag></Part></CompleteMultipartUpload>";

        var (status, body) = await SendCompleteAsync(uploadId, key, xml, ct);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("<Code>MalformedXML</Code>");
    }

    /// <summary>An upload id addresses one object. Quoting a real id against another key must not act on the
    /// session and then answer with the key the request named.</summary>
    [Fact]
    public async Task An_upload_id_used_against_a_different_key_is_NoSuchUpload()
    {
        var ct = TestContext.Current.CancellationToken;
        var (uploadId, key, etags) = await ThreeTinyPartsAsync("owned.bin");

        var complete = () => CompleteAsync(uploadId, "not-owned.bin", [1, 2, 3], etags);
        var list = () => _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "not-owned.bin", UploadId = uploadId }, ct);
        var abort = () => _s3.AbortMultipartUploadAsync(
            new AbortMultipartUploadRequest { BucketName = Bucket, Key = "not-owned.bin", UploadId = uploadId }, ct);

        await ShouldFailAsync(complete, HttpStatusCode.NotFound, "NoSuchUpload");
        await ShouldFailAsync(list, HttpStatusCode.NotFound, "NoSuchUpload");
        await ShouldFailAsync(abort, HttpStatusCode.NotFound, "NoSuchUpload");

        // Untouched: the session still belongs to the key it was created for.
        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = key, UploadId = uploadId }, ct);
        listed.Parts.Should().HaveCount(3);
    }

    // ---------------------------------------------------------------- the S3 part-size rules over HTTP

    /// <summary>A part shorter than 5 MiB is taken when it arrives — it may legitimately be the last one —
    /// and refused only at complete time, once a later part proves it was not. The session is left open, so
    /// the client can replace the part or abort (DS §6.2).</summary>
    [Fact]
    public async Task A_short_part_before_the_last_is_EntityTooSmall_at_complete()
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "short.bin" }, ct);

        var first = await UploadPartAsync(created.UploadId, "short.bin", 1, RandomBytes(MiB));
        var second = await UploadPartAsync(created.UploadId, "short.bin", 2, RandomBytes(6 * MiB));

        var act = () => CompleteAsync(created.UploadId, "short.bin", [1, 2], [first.ETag, second.ETag]);
        await ShouldFailAsync(act, HttpStatusCode.BadRequest, "EntityTooSmall");

        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "short.bin", UploadId = created.UploadId }, ct);
        listed.Parts.Should().HaveCount(2);

        var head = () => _s3.GetObjectMetadataAsync(Bucket, "short.bin", ct);
        (await head.Should().ThrowAsync<AmazonS3Exception>()).Which.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>The other end of the part-number range. Sent by hand because the SDK will not marshal a part
    /// number outside 1..10000 at all. (The 5 GiB <c>EntityTooLarge</c> ceiling is covered by
    /// <c>UploadSessionServiceS3Tests</c> with a length-only stream: putting 5 GiB on the wire to prove a
    /// check that runs before the body is read is not worth the run time.)</summary>
    [Fact]
    public async Task A_part_number_past_ten_thousand_is_refused_before_the_session_is_touched()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "range.bin" }, ct);

        var (status, body) = await PutPartRawAsync(created.UploadId, "range.bin", 10001, RandomBytes(1024), ct);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("<Code>InvalidArgument</Code>");

        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "range.bin", UploadId = created.UploadId }, ct);
        (listed.Parts ?? []).Should().BeEmpty();
    }

    // ---------------------------------------------------------------- (d) abort and listing

    [Fact]
    public async Task Abort_removes_the_session_and_ListMultipartUploads_stops_showing_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (uploadId, key, _) = await ThreeTinyPartsAsync("abort.bin");

        var before = await _s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket }, ct);
        before.MultipartUploads.Should().ContainSingle(u => u.UploadId == uploadId)
            .Which.Key.Should().Be(key);

        var aborted = await _s3.AbortMultipartUploadAsync(
            new AbortMultipartUploadRequest { BucketName = Bucket, Key = key, UploadId = uploadId }, ct);
        aborted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = () => _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = key, UploadId = uploadId }, ct);
        await ShouldFailAsync(list, HttpStatusCode.NotFound, "NoSuchUpload");

        var after = await _s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket }, ct);
        (after.MultipartUploads ?? []).Should().NotContain(u => u.UploadId == uploadId);
    }

    /// <summary>T7 / DS §6.2: the two upload surfaces are mutually invisible. A REST resumable session is
    /// not an S3 multipart upload — it has no upload id an S3 client could use and must never appear in
    /// <c>ListMultipartUploads</c> — and an S3 upload id is not a REST session id, so
    /// <c>GET /v1/uploads/{id}</c> does not find it. Only a Core-level test covered this before; it is an
    /// isolation guarantee about two HTTP surfaces, so it is worth asserting over HTTP.</summary>
    [Fact]
    public async Task A_REST_session_and_an_S3_upload_are_invisible_to_each_other()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rest = _factory.CreateClient();

        var restSession = await UploadsApiTests.BeginAsync(rest, $"/{Bucket}/rest-only.bin", 4 * MiB, ct);
        var (s3UploadId, _, _) = await ThreeTinyPartsAsync("s3-only.bin");

        var uploads = await _s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket }, ct);
        uploads.MultipartUploads.Should().ContainSingle(u => u.UploadId == s3UploadId);
        uploads.MultipartUploads.Should().NotContain(u => u.UploadId == restSession.UploadId);
        uploads.MultipartUploads.Should().NotContain(u => u.Key == "rest-only.bin");

        using var s3ById = await rest.GetAsync(UploadsHttp.UploadUri(s3UploadId), ct);
        s3ById.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var list = await rest.GetAsync("/v1/uploads", ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await list.JsonAsync(ct)).GetProperty("items").EnumerateArray().ToList();
        items.Should().Contain(i => i.GetProperty("uploadId").GetString() == restSession.UploadId);
        items.Should().NotContain(i => i.GetProperty("uploadId").GetString() == s3UploadId);
    }

    // ---------------------------------------------------------------- (e) the strict-ordering contract

    /// <summary>ADR-0014's S3 mapping, with the buffer switched off entirely: a part ahead of the one the
    /// session must forward next cannot be taken, so the client is told to slow down and retry — never that
    /// its part was bad. Sending them in order then works.</summary>
    [Fact]
    public async Task With_no_part_buffer_an_early_part_is_SlowDown_and_the_ordered_retry_succeeds()
    {
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["Upload:PartBufferBytes"] = "0";
        });

        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await factory.CreateS3CredentialAsync(ApiScope.Rw);
        using var s3 = S3TestClient.Create(factory, accessKeyId, secret);
        await s3.PutBucketAsync(Bucket, ct);

        byte[] one = RandomBytes(5 * MiB);
        byte[] two = RandomBytes(1024);

        var created = await s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "strict.bin" }, ct);

        // Sent by hand rather than through the SDK: AmazonS3Exception carries the status and the code but
        // not the response headers, and Retry-After is half of what SlowDown means to a client.
        using var raw = factory.CreateClient(token: "");
        using var early = S3TestClient.Signed(
            factory,
            HttpMethod.Put,
            $"/{Bucket}/strict.bin?partNumber=2&uploadId={Uri.EscapeDataString(created.UploadId)}",
            accessKeyId,
            secret,
            payloadHash: SigV4Parser.UnsignedPayload);
        early.Content = new ByteArrayContent(two);

        using var refused = await raw.SendAsync(early, ct);

        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter.Should().NotBeNull();
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("<Code>SlowDown</Code>");

        var first = await UploadPartAsync(s3, created.UploadId, "strict.bin", 1, one);
        var second = await UploadPartAsync(s3, created.UploadId, "strict.bin", 2, two);

        var completed = await CompleteAsync(s3, created.UploadId, "strict.bin", [1, 2], [first.ETag, second.ETag]);
        completed.ETag.Should().EndWith("-2\"");

        var head = await s3.GetObjectMetadataAsync(Bucket, "strict.bin", ct);
        head.ContentLength.Should().Be(one.Length + two.Length);
    }

    // ---------------------------------------------------------------- (f) resends

    [Fact]
    public async Task A_part_resent_with_the_same_bytes_is_accepted_and_different_bytes_are_InvalidPart()
    {
        byte[] one = RandomBytes(1024);

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "resend.bin" },
            TestContext.Current.CancellationToken);

        var first = await UploadPartAsync(created.UploadId, "resend.bin", 1, one);
        var again = await UploadPartAsync(created.UploadId, "resend.bin", 1, one);

        again.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        again.ETag.Should().Be(first.ETag);

        var different = () => UploadPartAsync(created.UploadId, "resend.bin", 1, RandomBytes(1024));
        await ShouldFailAsync(different, HttpStatusCode.BadRequest, "InvalidPart");
    }

    // ---------------------------------------------------------------- (g) aws-chunked parts

    /// <summary>The SDK's default checksum behaviour puts each part on the wire as
    /// <c>STREAMING-UNSIGNED-PAYLOAD-TRAILER</c>. What must be stored is the payload, never the framing.</summary>
    [Fact]
    public async Task A_part_sent_with_the_sdk_default_checksums_stores_the_payload_not_the_framing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw, "trailers");
        using var s3 = S3TestClient.Create(_factory, accessKeyId, secret, trailers: true);

        byte[] body = RandomBytes(64 * 1024);

        var created = await s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "chunked.bin" }, ct);

        var part = await UploadPartAsync(s3, created.UploadId, "chunked.bin", 1, body);
        part.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        part.ETag.Should().Be(Quoted(Md5Hex(body)));

        await CompleteAsync(s3, created.UploadId, "chunked.bin", [1], [part.ETag]);

        using var got = await _s3.GetObjectAsync(Bucket, "chunked.bin", ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        buffer.ToArray().Should().Equal(body);
    }

    // ---------------------------------------------------------------- (h) unknown upload ids

    [Fact]
    public async Task An_unknown_upload_id_is_NoSuchUpload_on_every_operation()
    {
        var ct = TestContext.Current.CancellationToken;
        const string Unknown = "not-an-upload-id";

        var part = () => UploadPartAsync(Unknown, "nope.bin", 1, RandomBytes(16));
        var list = () => _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "nope.bin", UploadId = Unknown }, ct);
        var complete = () => CompleteAsync(Unknown, "nope.bin", [1], [Quoted(Md5Hex([1]))]);
        var abort = () => _s3.AbortMultipartUploadAsync(
            new AbortMultipartUploadRequest { BucketName = Bucket, Key = "nope.bin", UploadId = Unknown }, ct);

        await ShouldFailAsync(part, HttpStatusCode.NotFound, "NoSuchUpload");
        await ShouldFailAsync(list, HttpStatusCode.NotFound, "NoSuchUpload");
        await ShouldFailAsync(complete, HttpStatusCode.NotFound, "NoSuchUpload");
        await ShouldFailAsync(abort, HttpStatusCode.NotFound, "NoSuchUpload");
    }

    // ---------------------------------------------------------------- (i) the whole-object checksum

    [Fact]
    public async Task Complete_verifies_the_declared_sha256_and_echoes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] body = RandomBytes(4096);

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "checked.bin" }, ct);
        var part = await UploadPartAsync(created.UploadId, "checked.bin", 1, body);

        var completed = await CompleteAsync(
            created.UploadId, "checked.bin", [1], [part.ETag], Convert.ToBase64String(SHA256.HashData(body)));

        completed.HttpStatusCode.Should().Be(HttpStatusCode.OK);
        completed.ChecksumSHA256.Should().Be(Convert.ToBase64String(SHA256.HashData(body)));
    }

    [Fact]
    public async Task Complete_with_a_wrong_sha256_is_BadDigest_and_creates_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] body = RandomBytes(4096);

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "wrong.bin" }, ct);
        var part = await UploadPartAsync(created.UploadId, "wrong.bin", 1, body);

        var act = () => CompleteAsync(
            created.UploadId,
            "wrong.bin",
            [1],
            [part.ETag],
            Convert.ToBase64String(SHA256.HashData("something else"u8.ToArray())));

        await ShouldFailAsync(act, HttpStatusCode.BadRequest, "BadDigest");

        var head = () => _s3.GetObjectMetadataAsync(Bucket, "wrong.bin", ct);
        (await head.Should().ThrowAsync<AmazonS3Exception>()).Which.StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------- helpers

    private Task<UploadPartResponse> UploadPartAsync(string uploadId, string key, int partNumber, byte[] data) =>
        UploadPartAsync(_s3, uploadId, key, partNumber, data);

    private static async Task<UploadPartResponse> UploadPartAsync(
        IAmazonS3 s3, string uploadId, string key, int partNumber, byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        return await s3.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = Bucket,
                Key = key,
                UploadId = uploadId,
                PartNumber = partNumber,
                PartSize = data.Length,
                InputStream = stream,
            },
            TestContext.Current.CancellationToken);
    }

    private Task<CompleteMultipartUploadResponse> CompleteAsync(
        string uploadId, string key, int[] partNumbers, string[] etags, string? checksumSha256 = null) =>
        CompleteAsync(_s3, uploadId, key, partNumbers, etags, checksumSha256);

    private static Task<CompleteMultipartUploadResponse> CompleteAsync(
        IAmazonS3 s3, string uploadId, string key, int[] partNumbers, string[] etags, string? checksumSha256 = null)
    {
        var request = new CompleteMultipartUploadRequest
        {
            BucketName = Bucket,
            Key = key,
            UploadId = uploadId,
            ChecksumSHA256 = checksumSha256,
            PartETags = [],
        };

        for (var i = 0; i < partNumbers.Length; i++)
        {
            request.PartETags.Add(new PartETag(partNumbers[i], etags[i]));
        }

        return s3.CompleteMultipartUploadAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>A hand-written <c>CompleteMultipartUpload</c> body, for the shapes the SDK will not put on
    /// the wire. Returns the status and the raw XML rather than an <c>AmazonS3Exception</c>.</summary>
    private Task<(HttpStatusCode Status, string Body)> CompleteRawAsync(
        string uploadId, string key, (int PartNumber, string ETag)[] parts, CancellationToken ct)
    {
        var xml = new StringBuilder("<CompleteMultipartUpload>");
        foreach (var (number, etag) in parts)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<Part><PartNumber>{number}</PartNumber>")
                .Append(CultureInfo.InvariantCulture, $"<ETag>{etag}</ETag></Part>");
        }

        xml.Append("</CompleteMultipartUpload>");

        return SendCompleteAsync(uploadId, key, xml.ToString(), ct);
    }

    private Task<(HttpStatusCode Status, string Body)> SendCompleteAsync(
        string uploadId, string key, string xml, CancellationToken ct) =>
        SendRawAsync(
            HttpMethod.Post,
            $"/{Bucket}/{key}?uploadId={Uri.EscapeDataString(uploadId)}",
            new StringContent(xml, Encoding.UTF8, "application/xml"),
            ct);

    private Task<(HttpStatusCode Status, string Body)> PutPartRawAsync(
        string uploadId, string key, int partNumber, byte[] data, CancellationToken ct) =>
        SendRawAsync(
            HttpMethod.Put,
            $"/{Bucket}/{key}?partNumber={partNumber.ToString(CultureInfo.InvariantCulture)}" +
            $"&uploadId={Uri.EscapeDataString(uploadId)}",
            new ByteArrayContent(data),
            ct);

    /// <summary>One hand-signed request with a body, for what the SDK refuses to send. The content is
    /// disposed with the request.</summary>
    private async Task<(HttpStatusCode Status, string Body)> SendRawAsync(
        HttpMethod method, string target, HttpContent content, CancellationToken ct)
    {
        using var client = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, method, target, _accessKeyId, _secret, payloadHash: SigV4Parser.UnsignedPayload);
        request.Content = content;

        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Three 1 KiB parts. Small on purpose: every case that uses them fails on the part LIST, which
    /// is checked before a single byte of the object is assembled, so the 5 MiB minimum never comes into
    /// it.</summary>
    private async Task<(string UploadId, string Key, string[] ETags)> ThreeTinyPartsAsync(string key)
    {
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = key },
            TestContext.Current.CancellationToken);

        var etags = new string[3];
        for (var n = 1; n <= 3; n++)
        {
            etags[n - 1] = (await UploadPartAsync(created.UploadId, key, n, RandomBytes(1024))).ETag;
        }

        return (created.UploadId, key, etags);
    }

    private static async Task<AmazonS3Exception> ShouldFailAsync<T>(
        Func<Task<T>> act, HttpStatusCode status, string code)
    {
        var thrown = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        thrown.StatusCode.Should().Be(status);
        thrown.ErrorCode.Should().Be(code);
        return thrown;
    }

    private async Task<JsonElement> StatAsync(string path, CancellationToken ct)
    {
        using var client = _factory.CreateClient(_factory.AdminToken);
        var response = await client.GetAsync(
            new Uri($"/v1/files/stat?path={Uri.EscapeDataString(path)}", UriKind.Relative), ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement.Clone();
    }

    private static byte[] RandomBytes(int size) => RandomNumberGenerator.GetBytes(size);

    private static string Md5Hex(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));

    private static string Quoted(string value) => $"\"{value}\"";
}
