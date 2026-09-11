using System.Net;
using System.Xml.Linq;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary>The operations psps does not really implement but must still answer the way S3 does (FS §14.2):
/// versioning and ACLs are no-ops with a canned document, object tags are stored as node metadata, and every
/// remaining subresource answers either the empty configuration S3 returns, the "not configured" 404 code
/// clients special-case, or <c>NotImplemented</c>. None of them may fall through to a real operation — a
/// <c>GET /bucket?policy</c> must never list the bucket.</summary>
public sealed class S3MiscTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);

        await _s3.PutBucketAsync("photos", TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    /// <summary>The empty document, not <c>Suspended</c>: "suspended" means versioning was on and then
    /// turned off, so a client is entitled to go looking for the old versions. rclone does exactly that, and
    /// its <c>purge</c> fails on the <c>?versions</c> listing psps has no answer for.</summary>
    [Fact]
    public async Task GetBucketVersioning_reports_a_bucket_that_never_had_versioning()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.GetBucketVersioningAsync(
            new GetBucketVersioningRequest { BucketName = "photos" }, ct);

        response.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        // The SDK spells "the document carried no Status element" as VersionStatus.Off.
        response.VersioningConfig.Status.Should().Be(VersionStatus.Off);
    }

    [Fact]
    public async Task PutBucketVersioning_is_accepted_and_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;

        var put = await _s3.PutBucketVersioningAsync(
            new PutBucketVersioningRequest
            {
                BucketName = "photos",
                VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
            },
            ct);

        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var read = await _s3.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = "photos" }, ct);
        read.VersioningConfig.Status.Should().Be(VersionStatus.Off);
    }

    [Fact]
    public async Task GetBucketAcl_is_a_canned_full_control_grant_to_psps()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _s3.GetBucketAclAsync(new GetBucketAclRequest { BucketName = "photos" }, ct);

        response.Owner.DisplayName.Should().Be("psps");
        response.Grants.Should().ContainSingle();
        response.Grants[0].Permission.Should().Be(S3Permission.FULL_CONTROL);
        response.Grants[0].Grantee.CanonicalUser.Should().Be("psps");
    }

    [Fact]
    public async Task GetObjectAcl_is_the_same_canned_grant()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("acl.txt", "hello", ct);

        var response = await _s3.GetObjectAclAsync(
            new GetObjectAclRequest { BucketName = "photos", Key = "acl.txt" }, ct);

        response.Grants.Should().ContainSingle();
        response.Grants[0].Permission.Should().Be(S3Permission.FULL_CONTROL);
        response.Grants[0].Grantee.CanonicalUser.Should().Be("psps");
    }

    [Fact]
    public async Task PutBucketAcl_and_PutObjectAcl_are_accepted_no_ops()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("acl-put.txt", "hello", ct);

        var bucket = await _s3.PutBucketAclAsync(
            new PutBucketAclRequest { BucketName = "photos", ACL = S3CannedACL.Private }, ct);
        bucket.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var obj = await _s3.PutObjectAclAsync(
            new PutObjectAclRequest { BucketName = "photos", Key = "acl-put.txt", ACL = S3CannedACL.Private }, ct);
        obj.HttpStatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>An ACL is still a statement about a particular thing, so it is a 404 for a thing that is not
    /// there rather than the canned document for everything.</summary>
    [Fact]
    public async Task GetObjectAcl_for_a_key_that_is_not_there_is_NoSuchKey()
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.GetObjectAclAsync(
            new GetObjectAclRequest { BucketName = "photos", Key = "ghost.txt" }, ct));

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        error.ErrorCode.Should().Be("NoSuchKey");
    }

    [Fact]
    public async Task Object_tags_round_trip_through_put_get_and_delete()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("tagged.txt", "hello", ct);

        var put = await _s3.PutObjectTaggingAsync(
            new PutObjectTaggingRequest
            {
                BucketName = "photos",
                Key = "tagged.txt",
                Tagging = new Tagging
                {
                    TagSet =
                    [
                        new Tag { Key = "k", Value = "v" },
                        new Tag { Key = "team", Value = "photos ops" },
                    ],
                },
            },
            ct);
        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tagged.txt" }, ct);
        read.Tagging.Should().HaveCount(2);
        read.Tagging.Should().ContainSingle(t => t.Key == "k" && t.Value == "v");
        read.Tagging.Should().ContainSingle(t => t.Key == "team" && t.Value == "photos ops");

        var deleted = await _s3.DeleteObjectTaggingAsync(
            new DeleteObjectTaggingRequest { BucketName = "photos", Key = "tagged.txt" }, ct);
        deleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);

        var empty = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tagged.txt" }, ct);
        empty.Tagging.Should().BeNullOrEmpty();
    }

    /// <summary>A bucket is a folder node and carries metadata exactly as a file does, so the same three
    /// operations work on one. Ruling: an untagged bucket answers an empty <c>TagSet</c> like an untagged
    /// object, not the <c>NoSuchTagSet</c> real S3 answers — one code for "there are no tags" is easier to
    /// use than two, and no client psps targets branches on it.</summary>
    [Fact]
    public async Task Bucket_tags_round_trip_the_same_way()
    {
        var ct = TestContext.Current.CancellationToken;

        var empty = await _s3.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = "photos" }, ct);
        empty.TagSet.Should().BeNullOrEmpty();

        await _s3.PutBucketTaggingAsync(
            new PutBucketTaggingRequest
            {
                BucketName = "photos",
                TagSet = [new Tag { Key = "owner", Value = "me" }],
            },
            ct);

        var read = await _s3.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = "photos" }, ct);
        read.TagSet.Should().ContainSingle(t => t.Key == "owner" && t.Value == "me");

        var deleted = await _s3.DeleteBucketTaggingAsync(
            new DeleteBucketTaggingRequest { BucketName = "photos" }, ct);
        deleted.HttpStatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Tags live in the node's metadata under a reserved <c>psps-</c> key, which is exactly why they
    /// must never come back out as an <c>x-amz-meta-*</c> header: a client that read one back and wrote it
    /// again would turn its own tags into user metadata.</summary>
    [Fact]
    public async Task Tags_are_stored_as_metadata_but_never_echoed_as_user_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await PutAsync("hidden.txt", "hello", ct);

        await _s3.PutObjectTaggingAsync(
            new PutObjectTaggingRequest
            {
                BucketName = "photos",
                Key = "hidden.txt",
                Tagging = new Tagging { TagSet = [new Tag { Key = "k", Value = "v" }] },
            },
            ct);

        var head = await _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = "photos", Key = "hidden.txt" }, ct);

        head.Metadata.Keys.Should().NotContain(k => k.Contains("psps-tags", StringComparison.OrdinalIgnoreCase));

        // The node itself carries them, under the reserved key and in the encoded form.
        await using var scope = _factory.Services.CreateAsyncScope();
        var names = scope.ServiceProvider.GetRequiredService<NamespaceService>();
        var info = await names.StatAsync(VirtualPath.Parse("/photos/hidden.txt"), ct);
        S3Metadata.Deserialize(info.Node.UserMetaJson)!["psps-tags"].Should().Be("k=v");
    }

    /// <summary>Setting tags must not throw away the metadata the object already carries.</summary>
    [Fact]
    public async Task Tagging_an_object_keeps_its_other_metadata()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "meta.txt",
                ContentBody = "hello",
                Metadata = { ["colour"] = "blue" },
            },
            ct);

        await _s3.PutObjectTaggingAsync(
            new PutObjectTaggingRequest
            {
                BucketName = "photos",
                Key = "meta.txt",
                Tagging = new Tagging { TagSet = [new Tag { Key = "k", Value = "v" }] },
            },
            ct);

        var head = await _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = "photos", Key = "meta.txt" }, ct);
        head.Metadata["colour"].Should().Be("blue");

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "meta.txt" }, ct);
        read.Tagging.Should().ContainSingle(t => t.Key == "k");
    }

    [Fact]
    public async Task PutObject_stores_the_tags_the_x_amz_tagging_header_carries()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "header-tags.txt",
                ContentBody = "hello",
                TagSet = [new Tag { Key = "a", Value = "1" }, new Tag { Key = "b", Value = "2" }],
            },
            ct);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "header-tags.txt" }, ct);

        read.Tagging.Should().HaveCount(2);
        read.Tagging.Should().ContainSingle(t => t.Key == "a" && t.Value == "1");
        read.Tagging.Should().ContainSingle(t => t.Key == "b" && t.Value == "2");
    }

    /// <summary>I4: the tags a client sets must not depend on how big its file is. A
    /// <c>CreateMultipartUpload</c> carrying <c>x-amz-tagging</c> stores exactly what a <c>PutObject</c>
    /// carrying it would — silently dropping them meant the same request kept its tags under the client's
    /// multipart cutoff and lost them above it, with a 200 either way.</summary>
    [Fact]
    public async Task CreateMultipartUpload_stores_the_tags_the_x_amz_tagging_header_carries()
    {
        var ct = TestContext.Current.CancellationToken;

        var created = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = "photos",
                Key = "tagged-multi.bin",
                TagSet = [new Tag { Key = "a", Value = "1" }, new Tag { Key = "b", Value = "2" }],
            },
            ct);

        var part = await _s3.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = "photos",
                Key = "tagged-multi.bin",
                UploadId = created.UploadId,
                PartNumber = 1,
                InputStream = new MemoryStream("multipart body"u8.ToArray()),
                PartSize = 14,
            },
            ct);

        await _s3.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest
            {
                BucketName = "photos",
                Key = "tagged-multi.bin",
                UploadId = created.UploadId,
                PartETags = [new PartETag(1, part.ETag)],
            },
            ct);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tagged-multi.bin" }, ct);

        read.Tagging.Should().HaveCount(2);
        read.Tagging.Should().ContainSingle(t => t.Key == "a" && t.Value == "1");
        read.Tagging.Should().ContainSingle(t => t.Key == "b" && t.Value == "2");
    }

    /// <summary>I4: the two directives are independent on S3, so replacing the metadata says nothing about
    /// the tags — with no <c>x-amz-tagging-directive</c> the copy is a tag COPY however the metadata was
    /// handled.</summary>
    [Fact]
    public async Task CopyObject_with_metadata_REPLACE_keeps_the_source_tags()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "tag-src.txt",
                ContentBody = "hello",
                TagSet = [new Tag { Key = "keep", Value = "me" }],
            },
            ct);

        await _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "tag-src.txt",
                DestinationBucket = "photos",
                DestinationKey = "tag-copy-meta.txt",
                MetadataDirective = S3MetadataDirective.REPLACE,
                Metadata = { ["colour"] = "green" },
            },
            ct);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tag-copy-meta.txt" }, ct);
        read.Tagging.Should().ContainSingle(t => t.Key == "keep" && t.Value == "me");

        var head = await _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = "photos", Key = "tag-copy-meta.txt" }, ct);
        head.Metadata["colour"].Should().Be("green");
    }

    [Fact]
    public async Task CopyObject_with_a_REPLACE_tagging_directive_takes_the_requests_tags()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "tag-src2.txt",
                ContentBody = "hello",
                TagSet = [new Tag { Key = "old", Value = "1" }],
            },
            ct);

        await _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "tag-src2.txt",
                DestinationBucket = "photos",
                DestinationKey = "tag-copy-replaced.txt",
                TaggingDirective = TaggingDirective.REPLACE,
                TagSet = [new Tag { Key = "new", Value = "2" }],
            },
            ct);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tag-copy-replaced.txt" }, ct);

        read.Tagging.Should().ContainSingle();
        read.Tagging.Should().ContainSingle(t => t.Key == "new" && t.Value == "2");
    }

    /// <summary>A <c>REPLACE</c> with no <c>x-amz-tagging</c> at all clears the tag set, exactly as a
    /// metadata <c>REPLACE</c> with no <c>x-amz-meta-*</c> clears the metadata.</summary>
    [Fact]
    public async Task CopyObject_with_a_REPLACE_tagging_directive_and_no_tags_clears_them()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "tag-src3.txt",
                ContentBody = "hello",
                TagSet = [new Tag { Key = "old", Value = "1" }],
            },
            ct);

        await _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "tag-src3.txt",
                DestinationBucket = "photos",
                DestinationKey = "tag-copy-cleared.txt",
                TaggingDirective = TaggingDirective.REPLACE,
            },
            ct);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "tag-copy-cleared.txt" }, ct);

        (read.Tagging ?? []).Should().BeEmpty();
    }

    /// <summary>I5: FS §14.3's 2 KiB is over what the node ENDS UP holding, and on a copy the tag set is
    /// folded in after the request's own <c>x-amz-meta-*</c> headers were counted. A metadata
    /// <c>REPLACE</c> that fits on its own is still refused once the source's tags land on top of it — and
    /// the code is <c>MetadataTooLarge</c>, because no tagging directive asked for anything here: it is the
    /// metadata this request brought that does not fit.</summary>
    [Fact]
    public async Task CopyObject_with_metadata_REPLACE_counts_the_source_tags_against_the_cap()
    {
        var ct = TestContext.Current.CancellationToken;

        var bulky = Enumerable.Range(0, 4)
            .Select(i => new Tag { Key = "k" + i + new string('a', 118), Value = new string('v', 250) })
            .ToList();

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "tag-cap-src.txt",
                ContentBody = "hello",
                TagSet = bulky,
            },
            ct);

        var act = () => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "tag-cap-src.txt",
                DestinationBucket = "photos",
                DestinationKey = "tag-cap-copy.txt",
                MetadataDirective = S3MetadataDirective.REPLACE,
                Metadata = { ["big"] = new string('m', 800) },
            },
            ct);

        var error = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("MetadataTooLarge");

        var ghost = () => _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = "photos", Key = "tag-cap-copy.txt" }, ct);
        (await ghost.Should().ThrowAsync<AmazonS3Exception>()).Which
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "a refused copy stores nothing");
    }

    /// <summary>I5, the other half: when it is the tagging directive that brought the overflow the code is
    /// <c>InvalidTag</c>, exactly as it is on <c>PutObjectTagging</c> — the request is a tagging request and
    /// the tags are what will not fit.</summary>
    [Fact]
    public async Task CopyObject_with_a_REPLACE_tagging_directive_that_breaks_the_cap_is_InvalidTag()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "tag-cap-src2.txt",
                ContentBody = "hello",
                Metadata = { ["big"] = new string('m', 1700) },
            },
            ct);

        var act = () => _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "tag-cap-src2.txt",
                DestinationBucket = "photos",
                DestinationKey = "tag-cap-copy2.txt",
                TaggingDirective = TaggingDirective.REPLACE,
                TagSet =
                [
                    new Tag { Key = "t1", Value = new string('v', 250) },
                    new Tag { Key = "t2", Value = new string('v', 250) },
                ],
            },
            ct);

        var error = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidTag");
    }

    /// <summary>I5: a copy onto its own key is legal whenever it actually changes something, and replacing
    /// the tag set is a change — S3 accepts it with no metadata directive at all. The object's own metadata
    /// and bytes are left exactly as they were.</summary>
    [Fact]
    public async Task Copying_an_object_onto_itself_may_replace_only_its_tags()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "self-tags.txt",
                ContentBody = "hello",
                Metadata = { ["colour"] = "green" },
                TagSet = [new Tag { Key = "old", Value = "1" }],
            },
            ct);

        var copy = await _s3.CopyObjectAsync(
            new CopyObjectRequest
            {
                SourceBucket = "photos",
                SourceKey = "self-tags.txt",
                DestinationBucket = "photos",
                DestinationKey = "self-tags.txt",
                TaggingDirective = TaggingDirective.REPLACE,
                TagSet = [new Tag { Key = "new", Value = "2" }],
            },
            ct);

        copy.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "self-tags.txt" }, ct);

        read.Tagging.Should().ContainSingle();
        read.Tagging.Should().ContainSingle(t => t.Key == "new" && t.Value == "2");

        var head = await _s3.GetObjectMetadataAsync(
            new GetObjectMetadataRequest { BucketName = "photos", Key = "self-tags.txt" }, ct);
        head.Metadata["colour"].Should().Be("green");
    }

    /// <summary>T8/M1: <c>PutObjectTagging</c> merges into the node's metadata, so it has to answer for the
    /// total. An object already holding nearly 2 KiB cannot be given a tag set on top of it.</summary>
    [Fact]
    public async Task PutObjectTagging_that_would_break_the_metadata_cap_is_InvalidTag()
    {
        var ct = TestContext.Current.CancellationToken;

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = "photos",
                Key = "stuffed.txt",
                ContentBody = "hello",
                Metadata = { ["k"] = new string('v', 2040) },
            },
            ct);

        var act = () => _s3.PutObjectTaggingAsync(
            new PutObjectTaggingRequest
            {
                BucketName = "photos",
                Key = "stuffed.txt",
                Tagging = new Tagging { TagSet = [new Tag { Key = "k", Value = "v" }] },
            },
            ct);

        var error = (await act.Should().ThrowAsync<AmazonS3Exception>()).Which;
        error.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        error.ErrorCode.Should().Be("InvalidTag");

        var read = await _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "stuffed.txt" }, ct);
        (read.Tagging ?? []).Should().BeEmpty("a refused tag set is not stored");
    }

    [Fact]
    public async Task Tagging_a_key_that_is_not_there_is_NoSuchKey()
    {
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.GetObjectTaggingAsync(
            new GetObjectTaggingRequest { BucketName = "photos", Key = "ghost.txt" }, ct));

        error.StatusCode.Should().Be(HttpStatusCode.NotFound);
        error.ErrorCode.Should().Be("NoSuchKey");
    }

    /// <summary>The subresources psps refuses outright. Every one of them is recognised, so none can be
    /// mistaken for a listing or an object read.</summary>
    [Theory]
    [InlineData("GET", "/photos?lifecycle")]
    [InlineData("PUT", "/photos?cors")]
    [InlineData("GET", "/photos?policy")]
    [InlineData("GET", "/photos?replication")]
    [InlineData("GET", "/photos?accelerate")]
    [InlineData("GET", "/photos?versions")]
    [InlineData("GET", "/photos/a.txt?torrent")]
    [InlineData("GET", "/photos?somethingNobodyHasHeardOf")]
    public async Task An_unimplemented_subresource_is_501_NotImplemented(string method, string target)
    {
        var ct = TestContext.Current.CancellationToken;

        var (status, error) = await ProbeAsync(new HttpMethod(method), target, ct);

        status.Should().Be(HttpStatusCode.NotImplemented);
        error!.Element("Code")!.Value.Should().Be("NotImplemented");
    }

    [Fact]
    public async Task UploadPartCopy_is_501_NotImplemented()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");

        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Put, "/photos/a.txt?partNumber=1&uploadId=u_1", _accessKeyId, _secret);
        request.Headers.TryAddWithoutValidation("x-amz-copy-source", "/photos/b.txt");

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        var error = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        error.Element("Code")!.Value.Should().Be("NotImplemented");
    }

    /// <summary>The "not configured" answers. A client probing these — <c>aws s3 ls</c> and Cyberduck both
    /// do — must get the code it special-cases, not a 501 it reports as a broken endpoint.</summary>
    [Theory]
    [InlineData("/photos?encryption", "ServerSideEncryptionConfigurationNotFoundError")]
    [InlineData("/photos?website", "NoSuchWebsiteConfiguration")]
    [InlineData("/photos?publicAccessBlock", "NoSuchPublicAccessBlockConfiguration")]
    [InlineData("/photos?ownershipControls", "OwnershipControlsNotFoundError")]
    public async Task A_configuration_that_was_never_set_is_404_with_the_code_clients_expect(
        string target, string code)
    {
        var ct = TestContext.Current.CancellationToken;

        var (status, error) = await ProbeAsync(HttpMethod.Get, target, ct);

        status.Should().Be(HttpStatusCode.NotFound);
        error!.Element("Code")!.Value.Should().Be(code);
    }

    [Theory]
    [InlineData("/photos?requestPayment", "RequestPaymentConfiguration")]
    [InlineData("/photos?logging", "BucketLoggingStatus")]
    [InlineData("/photos?notification", "NotificationConfiguration")]
    public async Task A_configuration_S3_answers_empty_is_200_with_the_empty_document(string target, string root)
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");

        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, target, _accessKeyId, _secret);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        document.Name.LocalName.Should().Be(root);
    }

    /// <summary>Task 4 deferred this: reading a subresource only needs <c>ro</c>, so a read-only credential
    /// is told what the server cannot do rather than being refused for a scope it does not need.</summary>
    [Fact]
    public async Task A_read_only_credential_reading_a_subresource_gets_the_subresource_answer_not_AccessDenied()
    {
        var ct = TestContext.Current.CancellationToken;
        var (roKeyId, roSecret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro);
        using var raw = _factory.CreateClient(token: "");

        using var lifecycle = S3TestClient.Signed(_factory, HttpMethod.Get, "/photos?lifecycle", roKeyId, roSecret);
        using var lifecycleResponse = await raw.SendAsync(lifecycle, ct);
        lifecycleResponse.StatusCode.Should().Be(HttpStatusCode.NotImplemented);

        using var website = S3TestClient.Signed(_factory, HttpMethod.Get, "/photos?website", roKeyId, roSecret);
        using var websiteResponse = await raw.SendAsync(website, ct);
        websiteResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Writing one still needs <c>rw</c>: the request is refused on authorisation before the server
    /// says anything about what it can do.</summary>
    [Fact]
    public async Task A_read_only_credential_writing_a_subresource_is_AccessDenied()
    {
        var ct = TestContext.Current.CancellationToken;
        var (roKeyId, roSecret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro);
        using var raw = _factory.CreateClient(token: "");

        using var request = S3TestClient.Signed(_factory, HttpMethod.Put, "/photos?cors", roKeyId, roSecret);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var error = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        error.Element("Code")!.Value.Should().Be("AccessDenied");
    }

    private async Task PutAsync(string key, string body, CancellationToken ct) =>
        await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = "photos", Key = key, ContentBody = body }, ct);

    private async Task<(HttpStatusCode Status, XElement? Error)> ProbeAsync(
        HttpMethod method, string target, CancellationToken ct)
    {
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, method, target, _accessKeyId, _secret);

        if (method == HttpMethod.Put)
        {
            request.Content = new ByteArrayContent([]);
        }

        using var response = await raw.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        return (response.StatusCode, text.Length == 0 ? null : XDocument.Parse(text).Root);
    }
}
