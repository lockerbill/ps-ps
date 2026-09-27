using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;

namespace Psps.Server.Tests.S3;

/// <summary>S3 <c>UploadPartCopy</c> (FS §14.2): a <c>?partNumber&amp;uploadId</c> PUT whose part content is
/// a byte range of an existing object rather than the request body. The range is read through
/// <c>DownloadService</c> and fed into the very same <c>UploadSessionService.WritePartAsync</c> an
/// <c>UploadPart</c> uses (DS §6.2), so ordering, the bounded part buffer (DS §6.3), the per-part MD5 and the
/// whole-object hash state are the ones an uploaded part goes through — an object assembled from copied parts
/// must be indistinguishable from the same object assembled from uploaded ones.</summary>
public sealed class UploadPartCopyTests : IAsyncLifetime
{
    private const string Bucket = "copies";
    private const string SourceBucket = "sources";
    private const string SourceKey = "dir/source file.bin";
    private const int MiB = 1024 * 1024;

    private static readonly XNamespace S3Ns = "http://s3.amazonaws.com/doc/2006-03-01/";

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    /// <summary>7 MiB, so it splits into a legal 5 MiB first part and a 2 MiB last one.</summary>
    private byte[] _source = [];

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["Upload:PartBufferBytes"] = (64 * MiB).ToString(CultureInfo.InvariantCulture);
        });

        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);

        var ct = TestContext.Current.CancellationToken;
        await _s3.PutBucketAsync(Bucket, ct);
        await _s3.PutBucketAsync(SourceBucket, ct);

        _source = RandomNumberGenerator.GetBytes(7 * MiB);
        await PutAsync(_s3, SourceBucket, SourceKey, _source, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    // ---------------------------------------------------------------- the pipeline is UploadPart's

    /// <summary>Two ranges of a source object in another bucket (whose key needs URL-encoding) copied as
    /// parts 1 and 2, then completed. The object's bytes, its composite ETag and its SHA-256 must be exactly
    /// what uploading the same two slices with <c>UploadPart</c> produces — and the composite ETag is also
    /// computed here, independently, from the two slices.
    ///
    /// <para>The assembled object is deliberately NOT the source (part 2 re-reads bytes part 1 already
    /// covered): an object with the source's content would be deduplicated onto the source's blob and report
    /// that blob's single-part ETag, which would prove nothing about the parts.</para></summary>
    [Fact]
    public async Task Copied_parts_complete_to_the_same_object_as_the_equivalent_uploaded_parts()
    {
        var ct = TestContext.Current.CancellationToken;
        var one = _source.AsSpan(0, 5 * MiB).ToArray();
        var two = _source.AsSpan(MiB, 2 * MiB).ToArray();
        byte[] expected = [.. one, .. two];

        var copied = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "copied.bin" }, ct);
        var first = await CopyPartAsync(_s3, copied.UploadId, "copied.bin", 1, 0, (5 * MiB) - 1, ct);
        var second = await CopyPartAsync(_s3, copied.UploadId, "copied.bin", 2, MiB, (3 * MiB) - 1, ct);

        first.ETag.Should().Be(Quoted(Md5Hex(one)), "a copied part's ETag is its MD5, exactly like UploadPart's");
        second.ETag.Should().Be(Quoted(Md5Hex(two)));

        var copiedDone = await CompleteAsync(_s3, copied.UploadId, "copied.bin", first.ETag, second.ETag, ct);

        var composite = Md5Hex([.. MD5.HashData(one), .. MD5.HashData(two)]);
        copiedDone.ETag.Should().Be(Quoted(composite + "-2"));

        var uploaded = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "uploaded.bin" }, ct);
        var upOne = await UploadPartAsync(_s3, uploaded.UploadId, "uploaded.bin", 1, one, ct);
        var upTwo = await UploadPartAsync(_s3, uploaded.UploadId, "uploaded.bin", 2, two, ct);
        var uploadedDone = await CompleteAsync(_s3, uploaded.UploadId, "uploaded.bin", upOne.ETag, upTwo.ETag, ct);

        uploadedDone.ETag.Should().Be(copiedDone.ETag);

        (await GetBytesAsync(Bucket, "copied.bin", ct)).Should().Equal(expected);

        var copiedStat = await StatAsync($"/{Bucket}/copied.bin", ct);
        var uploadedStat = await StatAsync($"/{Bucket}/uploaded.bin", ct);
        copiedStat.GetProperty("sha256").GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(expected)));
        copiedStat.GetProperty("sha256").GetString().Should().Be(uploadedStat.GetProperty("sha256").GetString());
    }

    /// <summary>No <c>x-amz-copy-source-range</c> means the whole source object is the part.</summary>
    [Fact]
    public async Task Without_a_range_the_whole_source_object_is_the_part()
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "whole.bin" }, ct);

        var part = await _s3.CopyPartAsync(
            new CopyPartRequest
            {
                SourceBucket = SourceBucket,
                SourceKey = SourceKey,
                DestinationBucket = Bucket,
                DestinationKey = "whole.bin",
                UploadId = created.UploadId,
                PartNumber = 1,
            },
            ct);

        part.ETag.Should().Be(Quoted(Md5Hex(_source)));

        await CompleteAsync(_s3, created.UploadId, "whole.bin", part.ETag, null, ct);
        (await GetBytesAsync(Bucket, "whole.bin", ct)).Should().Equal(_source);
    }

    /// <summary>The response body S3 defines for the operation, in the S3 namespace: the part's quoted MD5
    /// and an ISO-8601 <c>LastModified</c>.</summary>
    [Fact]
    public async Task The_response_is_a_CopyPartResult_with_the_part_ETag_and_LastModified()
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "shape.bin" }, ct);

        var (status, body) = await SendCopyAsync(
            created.UploadId,
            "shape.bin",
            1,
            [("x-amz-copy-source", $"/{SourceBucket}/{Uri.EscapeDataString("dir")}/{Uri.EscapeDataString("source file.bin")}"),
             ("x-amz-copy-source-range", "bytes=10-1033")],
            ct);

        status.Should().Be(HttpStatusCode.OK);
        var root = XDocument.Parse(body).Root!;
        root.Name.Should().Be(S3Ns + "CopyPartResult");
        root.Element(S3Ns + "ETag")!.Value.Should().Be(Quoted(Md5Hex(_source.AsSpan(10, 1024).ToArray())));

        var lastModified = root.Element(S3Ns + "LastModified")!.Value;
        DateTimeOffset.TryParseExact(
                lastModified,
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed)
            .Should().BeTrue(lastModified);
        parsed.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    // ---------------------------------------------------------------- ordering and the part buffer

    /// <summary>Part 2 copied before part 1: it is buffered behind the gap exactly as an uploaded part 2
    /// would be (ListParts reports it while part 1 is still missing), then drained when part 1 arrives.</summary>
    [Fact]
    public async Task A_copied_part_ahead_of_the_gap_is_buffered_and_drained_like_an_uploaded_one()
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "reordered.bin" }, ct);

        var second = await CopyPartAsync(_s3, created.UploadId, "reordered.bin", 2, 5 * MiB, _source.Length - 1, ct);

        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "reordered.bin", UploadId = created.UploadId }, ct);
        listed.Parts.Select(p => p.PartNumber).Should().Equal(2);
        listed.Parts[0].Size.Should().Be(2 * MiB);

        var first = await CopyPartAsync(_s3, created.UploadId, "reordered.bin", 1, 0, (5 * MiB) - 1, ct);

        await CompleteAsync(_s3, created.UploadId, "reordered.bin", first.ETag, second.ETag, ct);
        (await GetBytesAsync(Bucket, "reordered.bin", ct)).Should().Equal(_source);
    }

    /// <summary>With no part buffer an early copied part is <c>SlowDown</c>, the answer an early uploaded
    /// part gets (DS §6.3) — proof that it took the same forward/buffer decision.</summary>
    [Fact]
    public async Task With_no_part_buffer_an_early_copied_part_is_SlowDown()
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
        await s3.PutBucketAsync(SourceBucket, ct);
        await PutAsync(s3, SourceBucket, SourceKey, _source, ct);

        var created = await s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "strict.bin" }, ct);

        await ShouldFailAsync(
            () => CopyPartAsync(s3, created.UploadId, "strict.bin", 2, 5 * MiB, _source.Length - 1, ct),
            HttpStatusCode.ServiceUnavailable,
            "SlowDown");

        var first = await CopyPartAsync(s3, created.UploadId, "strict.bin", 1, 0, (5 * MiB) - 1, ct);
        var second = await CopyPartAsync(s3, created.UploadId, "strict.bin", 2, 5 * MiB, _source.Length - 1, ct);
        await CompleteAsync(s3, created.UploadId, "strict.bin", first.ETag, second.ETag, ct);

        using var got = await s3.GetObjectAsync(Bucket, "strict.bin", ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        buffer.ToArray().Should().Equal(_source);
    }

    // ---------------------------------------------------------------- refusals

    /// <summary>A well-formed range that reaches past the source is <c>400 InvalidArgument</c>, as AWS and
    /// MinIO answer it (ruling R15), not a <c>GET</c>'s <c>416 InvalidRange</c>.</summary>
    [Fact]
    public async Task A_range_beyond_the_source_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "beyond.bin" }, ct);

        await ShouldFailAsync(
            () => CopyPartAsync(_s3, created.UploadId, "beyond.bin", 1, 0, _source.Length, ct),
            HttpStatusCode.BadRequest,
            "InvalidArgument");

        await ShouldFailAsync(
            () => CopyPartAsync(_s3, created.UploadId, "beyond.bin", 1, _source.Length, _source.Length + 10, ct),
            HttpStatusCode.BadRequest,
            "InvalidArgument");
    }

    /// <summary>Only <c>bytes=first-last</c> is a copy range: an open-ended, suffix, multi-range or reversed
    /// value is <c>InvalidArgument</c>, never read as "the rest of the object".</summary>
    [Theory]
    [InlineData("bytes=0-")]
    [InlineData("bytes=-100")]
    [InlineData("bytes=10-5")]
    [InlineData("bytes=0-1,5-9")]
    [InlineData("items=0-9")]
    [InlineData("bytes=a-b")]
    public async Task A_malformed_copy_range_is_InvalidArgument(string range)
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "malformed.bin" }, ct);

        var (status, body) = await SendCopyAsync(
            created.UploadId,
            "malformed.bin",
            1,
            [("x-amz-copy-source", $"/{SourceBucket}/{Uri.EscapeDataString(SourceKey)}"), ("x-amz-copy-source-range", range)],
            ct);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("<Code>InvalidArgument</Code>");
    }

    [Fact]
    public async Task A_missing_source_is_NoSuchKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "missing.bin" }, ct);

        await ShouldFailAsync(
            () => _s3.CopyPartAsync(
                new CopyPartRequest
                {
                    SourceBucket = SourceBucket,
                    SourceKey = "no-such-object.bin",
                    DestinationBucket = Bucket,
                    DestinationKey = "missing.bin",
                    UploadId = created.UploadId,
                    PartNumber = 1,
                },
                ct),
            HttpStatusCode.NotFound,
            "NoSuchKey");
    }

    /// <summary>A folder is the object <c>"&lt;key&gt;/"</c> and nothing else (FS §14.1), so neither
    /// spelling of a folder can be a copy source.</summary>
    [Fact]
    public async Task A_folder_is_not_a_copy_source()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "folder.bin" }, ct);

        foreach (var source in new[] { $"/{SourceBucket}/dir", $"/{SourceBucket}/dir/" })
        {
            var (status, body) = await SendCopyAsync(
                created.UploadId, "folder.bin", 1, [("x-amz-copy-source", source)], ct);

            status.Should().Be(HttpStatusCode.NotFound, source);
            body.Should().Contain("<Code>NoSuchKey</Code>");
        }
    }

    [Fact]
    public async Task A_copy_source_if_match_that_does_not_hold_is_PreconditionFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "conditional.bin" }, ct);

        await ShouldFailAsync(
            () => _s3.CopyPartAsync(
                new CopyPartRequest
                {
                    SourceBucket = SourceBucket,
                    SourceKey = SourceKey,
                    DestinationBucket = Bucket,
                    DestinationKey = "conditional.bin",
                    UploadId = created.UploadId,
                    PartNumber = 1,
                    ETagToMatch = ["\"0123456789abcdef0123456789abcdef\""],
                },
                ct),
            HttpStatusCode.PreconditionFailed,
            "PreconditionFailed");

        await ShouldFailAsync(
            () => _s3.CopyPartAsync(
                new CopyPartRequest
                {
                    SourceBucket = SourceBucket,
                    SourceKey = SourceKey,
                    DestinationBucket = Bucket,
                    DestinationKey = "conditional.bin",
                    UploadId = created.UploadId,
                    PartNumber = 1,
                    ETagsToNotMatch = [Quoted(Md5Hex(_source))],
                },
                ct),
            HttpStatusCode.PreconditionFailed,
            "PreconditionFailed");

        // The same condition holding lets the copy through.
        var head = await _s3.GetObjectMetadataAsync(SourceBucket, SourceKey, ct);
        var ok = await _s3.CopyPartAsync(
            new CopyPartRequest
            {
                SourceBucket = SourceBucket,
                SourceKey = SourceKey,
                DestinationBucket = Bucket,
                DestinationKey = "conditional.bin",
                UploadId = created.UploadId,
                PartNumber = 1,
                ETagToMatch = [head.ETag],
            },
            ct);
        ok.ETag.Should().Be(Quoted(Md5Hex(_source)));
    }

    /// <summary>There is no versioning, so the only version a copy source may name is <c>null</c> — any
    /// other id names content psps does not have, and copying the current bytes instead would be wrong.</summary>
    [Fact]
    public async Task A_copy_source_version_other_than_null_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "versioned.bin" }, ct);
        var source = $"/{SourceBucket}/{Uri.EscapeDataString(SourceKey)}";

        var (refused, body) = await SendCopyAsync(
            created.UploadId, "versioned.bin", 1, [("x-amz-copy-source", source + "?versionId=3HL4kqtJlcpXroDTDmJ")], ct);
        refused.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("<Code>InvalidArgument</Code>");

        var (accepted, _) = await SendCopyAsync(
            created.UploadId, "versioned.bin", 1, [("x-amz-copy-source", source + "?versionId=null")], ct);
        accepted.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unknown_upload_id_is_NoSuchUpload()
    {
        var ct = TestContext.Current.CancellationToken;

        await ShouldFailAsync(
            () => CopyPartAsync(_s3, "no-such-upload", "nowhere.bin", 1, 0, 1023, ct),
            HttpStatusCode.NotFound,
            "NoSuchUpload");
    }

    /// <summary>A copied part writes to the destination upload, so it needs <c>rw</c> (DS §9.2) — a
    /// read-only credential is refused before anything is read or written.</summary>
    [Fact]
    public async Task A_read_only_credential_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = Bucket, Key = "readonly.bin" }, ct);

        var (roKey, roSecret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro, "reader");
        using var reader = S3TestClient.Create(_factory, roKey, roSecret);

        await ShouldFailAsync(
            () => CopyPartAsync(reader, created.UploadId, "readonly.bin", 1, 0, 1023, ct),
            HttpStatusCode.Forbidden,
            "AccessDenied");

        var listed = await _s3.ListPartsAsync(
            new ListPartsRequest { BucketName = Bucket, Key = "readonly.bin", UploadId = created.UploadId }, ct);
        listed.Parts.Should().BeNullOrEmpty();
    }

    // ---------------------------------------------------------------- helpers

    private static Task<CopyPartResponse> CopyPartAsync(
        IAmazonS3 s3, string uploadId, string key, int partNumber, long first, long last, CancellationToken ct) =>
        s3.CopyPartAsync(
            new CopyPartRequest
            {
                SourceBucket = SourceBucket,
                SourceKey = SourceKey,
                DestinationBucket = Bucket,
                DestinationKey = key,
                UploadId = uploadId,
                PartNumber = partNumber,
                FirstByte = first,
                LastByte = last,
            },
            ct);

    private static async Task<UploadPartResponse> UploadPartAsync(
        IAmazonS3 s3, string uploadId, string key, int partNumber, byte[] data, CancellationToken ct)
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
            ct);
    }

    private static Task<CompleteMultipartUploadResponse> CompleteAsync(
        IAmazonS3 s3, string uploadId, string key, string firstETag, string? secondETag, CancellationToken ct)
    {
        var request = new CompleteMultipartUploadRequest
        {
            BucketName = Bucket,
            Key = key,
            UploadId = uploadId,
            PartETags = [new PartETag(1, firstETag)],
        };

        if (secondETag is not null)
        {
            request.PartETags.Add(new PartETag(2, secondETag));
        }

        return s3.CompleteMultipartUploadAsync(request, ct);
    }

    private static async Task PutAsync(IAmazonS3 s3, string bucket, string key, byte[] data, CancellationToken ct)
    {
        using var stream = new MemoryStream(data, writable: false);
        await s3.PutObjectAsync(
            new PutObjectRequest { BucketName = bucket, Key = key, InputStream = stream, AutoCloseStream = false },
            ct);
    }

    /// <summary>One hand-signed <c>UploadPartCopy</c>, for the shapes the SDK will not put on the wire and
    /// for reading the raw response body.</summary>
    private async Task<(HttpStatusCode Status, string Body)> SendCopyAsync(
        string uploadId,
        string key,
        int partNumber,
        (string Name, string Value)[] headers,
        CancellationToken ct)
    {
        using var client = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Put,
            $"/{Bucket}/{key}?partNumber={partNumber.ToString(CultureInfo.InvariantCulture)}" +
            $"&uploadId={Uri.EscapeDataString(uploadId)}",
            _accessKeyId,
            _secret);

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<byte[]> GetBytesAsync(string bucket, string key, CancellationToken ct)
    {
        using var got = await _s3.GetObjectAsync(bucket, key, ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private async Task<JsonElement> StatAsync(string path, CancellationToken ct)
    {
        using var client = _factory.CreateClient(_factory.AdminToken);
        var response = await client.GetAsync(
            new Uri($"/v1/files/stat?path={Uri.EscapeDataString(path)}", UriKind.Relative), ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement.Clone();
    }

    private static async Task ShouldFailAsync<T>(Func<Task<T>> act, HttpStatusCode status, string code)
    {
        var thrown = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        thrown.StatusCode.Should().Be(status);
        thrown.ErrorCode.Should().Be(code);
    }

    private static string Md5Hex(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));

    private static string Quoted(string value) => $"\"{value}\"";
}
