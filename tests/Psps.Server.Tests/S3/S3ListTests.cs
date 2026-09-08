using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.S3;

/// <summary>`ListObjectsV2` and legacy `ListObjects` (FS §14.1) through the AWS SDK, over a namespace seeded
/// with the REST API — so the listing is asserted against the same tree a psps user would have built.</summary>
public sealed class S3ListTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        await _factory.AddLocalFsPartitionAsync("p1");
        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);

        using var rest = _factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;

        foreach (var path in (string[])
                 [
                     "/photos/2024/a.jpg",
                     "/photos/2024/b.jpg",
                     "/photos/2025-notes.txt",
                     "/photos/2025/c.jpg",
                     "/photos/2025/sub/d.jpg",
                     "/photos/README",
                 ])
        {
            using var response = await rest.PutContentAsync(path, "hello"u8.ToArray(), ct: ct);
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
        }

        using var folder = await rest.PostAsJsonAsync("/v1/folders", new { path = "/photos/empty" }, ct);
        folder.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task ListObjectsV2_with_a_delimiter_folds_folders_into_common_prefixes()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = "photos", Delimiter = "/" }, ct);

        response.S3Objects.Select(o => o.Key).Should().Equal("2025-notes.txt", "README");
        response.CommonPrefixes.Should().Equal("2024/", "2025/", "empty/");
        response.KeyCount.Should().Be(5);
        response.IsTruncated.Should().BeFalse();
        response.Prefix.Should().BeEmpty();
        response.Delimiter.Should().Be("/");
        response.Name.Should().Be("photos");
    }

    [Fact]
    public async Task Every_listed_object_carries_its_etag_size_last_modified_and_storage_class()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = "photos" }, ct);

        var readme = response.S3Objects.Single(o => o.Key == "README");
        readme.Size.Should().Be(5);
        readme.ETag.Should().NotBeNullOrEmpty();
        readme.LastModified.Should().NotBeNull();
        readme.StorageClass.Should().Be(S3StorageClass.Standard);
    }

    [Fact]
    public async Task ListObjectsV2_without_a_delimiter_returns_folder_markers_as_zero_byte_keys()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = "photos" }, ct);

        response.S3Objects.Select(o => o.Key).Should().Equal(
            "2024/",
            "2024/a.jpg",
            "2024/b.jpg",
            "2025-notes.txt",
            "2025/",
            "2025/c.jpg",
            "2025/sub/",
            "2025/sub/d.jpg",
            "README",
            "empty/");

        var marker = response.S3Objects.Single(o => o.Key == "empty/");
        marker.Size.Should().Be(0);
        marker.ETag.Should().Be("\"d41d8cd98f00b204e9800998ecf8427e\"");
    }

    [Fact]
    public async Task ListObjects_v1_never_returns_folder_markers()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsAsync(new ListObjectsRequest { BucketName = "photos" }, ct);

        response.S3Objects.Select(o => o.Key).Should().Equal(
            "2024/a.jpg", "2024/b.jpg", "2025-notes.txt", "2025/c.jpg", "2025/sub/d.jpg", "README");
    }

    [Fact]
    public async Task A_continuation_token_walks_the_whole_listing_exactly_once()
    {
        var ct = TestContext.Current.CancellationToken;

        var keys = new List<string>();
        var prefixes = new List<string>();
        string? token = null;

        for (var page = 0; page < 20; page++)
        {
            var response = await _s3.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = "photos",
                    Delimiter = "/",
                    MaxKeys = 2,
                    ContinuationToken = token,
                },
                ct);

            // The SDK leaves a list null rather than empty when the element is absent, and a page can hold
            // only common prefixes or only keys.
            var pageObjects = response.S3Objects ?? [];
            var pagePrefixes = response.CommonPrefixes ?? [];

            response.MaxKeys.Should().Be(2);
            (pageObjects.Count + pagePrefixes.Count).Should().BeLessThanOrEqualTo(2);
            response.KeyCount.Should().Be(pageObjects.Count + pagePrefixes.Count);
            response.ContinuationToken.Should().Be(token);

            keys.AddRange(pageObjects.Select(o => o.Key));
            prefixes.AddRange(pagePrefixes);

            if (response.IsTruncated != true)
            {
                response.NextContinuationToken.Should().BeNull();
                keys.Should().Equal("2025-notes.txt", "README");
                prefixes.Should().Equal("2024/", "2025/", "empty/");
                return;
            }

            response.NextContinuationToken.Should().NotBeNullOrEmpty();
            token = response.NextContinuationToken;
        }

        throw new InvalidOperationException("Paging did not terminate.");
    }

    [Fact]
    public async Task Start_after_skips_everything_up_to_and_including_that_key()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = "photos", Delimiter = "/", StartAfter = "2025/" }, ct);

        response.StartAfter.Should().Be("2025/");
        response.S3Objects.Select(o => o.Key).Should().Equal("README");
        response.CommonPrefixes.Should().Equal("empty/");
    }

    [Fact]
    public async Task A_prefix_lists_one_level_below_itself()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = "photos", Prefix = "2025/", Delimiter = "/" }, ct);

        response.Prefix.Should().Be("2025/");
        response.S3Objects.Select(o => o.Key).Should().Equal("2025/c.jpg");
        response.CommonPrefixes.Should().Equal("2025/sub/");
    }

    [Fact]
    public async Task ListObjects_v1_pages_with_a_marker_and_reports_the_next_one()
    {
        var ct = TestContext.Current.CancellationToken;

        var first = await _s3.ListObjectsAsync(
            new ListObjectsRequest { BucketName = "photos", Delimiter = "/", MaxKeys = 2 }, ct);

        first.Marker.Should().BeNullOrEmpty();
        first.IsTruncated.Should().BeTrue();
        first.CommonPrefixes.Should().Equal("2024/");
        first.S3Objects.Select(o => o.Key).Should().Equal("2025-notes.txt");

        // With a delimiter the next marker is the last thing emitted, common prefix or key alike.
        first.NextMarker.Should().Be("2025-notes.txt");

        var second = await _s3.ListObjectsAsync(
            new ListObjectsRequest { BucketName = "photos", Delimiter = "/", MaxKeys = 2, Marker = first.NextMarker }, ct);

        second.Marker.Should().Be("2025-notes.txt");
        second.CommonPrefixes.Should().Equal("2025/");
        second.S3Objects.Select(o => o.Key).Should().Equal("README");
    }

    [Fact]
    public async Task ListObjects_v1_has_no_key_count()
    {
        var ct = TestContext.Current.CancellationToken;

        var body = await RawListAsync("/photos", ct);

        body.Elements().Select(e => e.Name.LocalName).Should().NotContain("KeyCount");
        body.Elements().Select(e => e.Name.LocalName).Should().Contain("Marker");
    }

    [Fact]
    public async Task Max_keys_of_zero_lists_nothing_and_is_not_truncated()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = "photos", MaxKeys = 0 }, ct);

        response.S3Objects.Should().BeNullOrEmpty();
        response.CommonPrefixes.Should().BeNullOrEmpty();
        response.KeyCount.Should().Be(0);
        response.IsTruncated.Should().BeFalse();
        response.MaxKeys.Should().Be(0);
    }

    [Fact]
    public async Task Max_keys_above_the_cap_is_clamped_to_a_thousand()
    {
        var ct = TestContext.Current.CancellationToken;

        var body = await RawListAsync("/photos?list-type=2&max-keys=2000", ct);

        body.Elements().Single(e => e.Name.LocalName == "MaxKeys").Value.Should().Be("1000");
        body.Elements().Single(e => e.Name.LocalName == "IsTruncated").Value.Should().Be("false");
    }

    [Fact]
    public async Task A_negative_max_keys_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/photos?list-type=2&max-keys=-1", _accessKeyId, _secret);

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        error.Element("Code")!.Value.Should().Be("InvalidArgument");
    }

    [Fact]
    public async Task A_continuation_token_that_is_not_ours_is_InvalidArgument()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/photos?list-type=2&continuation-token=%21%21%21%21", _accessKeyId, _secret);

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        error.Element("Code")!.Value.Should().Be("InvalidArgument");
    }

    [Fact]
    public async Task Listing_a_bucket_that_does_not_exist_is_404_NoSuchBucket()
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = "missing" }, ct));

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        error.ErrorCode.Should().Be("NoSuchBucket");
    }

    [Fact]
    public async Task Encoding_type_url_percent_encodes_the_keys_in_the_body()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rest = _factory.CreateClient();
        using var seeded = await rest.PutContentAsync("/enc/a b+c.txt", "hi"u8.ToArray(), ct: ct);
        seeded.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);

        var body = await RawListAsync("/enc?list-type=2&encoding-type=url", ct);

        var key = body.Elements().Single(e => e.Name.LocalName == "Contents")
            .Elements().Single(e => e.Name.LocalName == "Key").Value;
        key.Should().Be("a%20b%2Bc.txt");
        body.Elements().Single(e => e.Name.LocalName == "EncodingType").Value.Should().Be("url");

        // The SDK hands the encoded key straight through — it does not undo `encoding-type` for the caller —
        // so what matters is that the encoding is the standard one and round-trips exactly.
        var sdk = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = "enc", Encoding = EncodingType.Url }, ct);
        sdk.S3Objects.Select(o => o.Key).Should().Equal("a%20b%2Bc.txt");
        Uri.UnescapeDataString(sdk.S3Objects[0].Key).Should().Be("a b+c.txt");

        // Without `encoding-type` the key comes back verbatim, which is what the SDK's default asks for.
        var plain = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = "enc" }, ct);
        plain.S3Objects.Select(o => o.Key).Should().Equal("a b+c.txt");
    }

    /// <summary>The raw `ListBucketResult` element, for the parts the SDK's model does not surface (whether
    /// `KeyCount` was written at all, what `MaxKeys` was echoed as, how a key was encoded).</summary>
    private async Task<XElement> RawListAsync(string target, CancellationToken ct)
    {
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, target, _accessKeyId, _secret);

        using var response = await raw.SendAsync(request, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
    }
}
