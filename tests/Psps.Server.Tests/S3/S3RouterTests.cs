using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Psps.Core.Domain;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary>The router's pure halves: which operation a method plus query keys names (DS §10.2), what scope
/// it needs (DS §9.2), and how a request is split into bucket and key in both addressing styles (FS §14.1).
/// Tasks 5–8 replace handler bodies behind these, so the table is pinned here rather than only through the
/// operations that happen to be implemented today.</summary>
public sealed class S3RouterTests
{
    public static TheoryData<string, string, string, S3Operation> Dispatch() => new()
    {
        { "GET", "/", "", S3Operation.ListBuckets },
        { "GET", "/photos", "", S3Operation.ListObjects },
        { "GET", "/photos", "?list-type=2", S3Operation.ListObjectsV2 },
        { "HEAD", "/photos", "", S3Operation.HeadBucket },
        { "PUT", "/photos", "", S3Operation.CreateBucket },
        { "DELETE", "/photos", "", S3Operation.DeleteBucket },
        { "GET", "/photos", "?location", S3Operation.GetBucketLocation },
        { "GET", "/photos", "?versioning", S3Operation.GetBucketVersioning },
        { "PUT", "/photos", "?versioning", S3Operation.PutBucketVersioning },
        { "GET", "/photos", "?acl", S3Operation.GetBucketAcl },
        { "PUT", "/photos", "?acl", S3Operation.PutBucketAcl },
        { "GET", "/photos", "?tagging", S3Operation.GetBucketTagging },
        { "GET", "/photos", "?uploads", S3Operation.ListMultipartUploads },
        { "POST", "/photos", "?delete", S3Operation.DeleteObjects },
        { "GET", "/photos", "?lifecycle", S3Operation.GetSubresource },
        { "PUT", "/photos", "?cors", S3Operation.PutSubresource },
        { "GET", "/photos", "?policy", S3Operation.GetSubresource },
        { "GET", "/photos", "?somethingNobodyHasHeardOf", S3Operation.GetSubresource },
        { "GET", "/photos/a.jpg", "?torrent", S3Operation.GetSubresource },
        { "GET", "/photos/a.jpg", "", S3Operation.GetObject },
        { "HEAD", "/photos/a.jpg", "", S3Operation.HeadObject },
        { "PUT", "/photos/a.jpg", "", S3Operation.PutObject },
        { "DELETE", "/photos/a.jpg", "", S3Operation.DeleteObject },
        { "GET", "/photos/a.jpg", "?acl", S3Operation.GetObjectAcl },
        { "PUT", "/photos/a.jpg", "?acl", S3Operation.PutObjectAcl },
        { "PUT", "/photos/a.jpg", "?tagging", S3Operation.PutObjectTagging },
        { "DELETE", "/photos/a.jpg", "?tagging", S3Operation.DeleteObjectTagging },
        { "POST", "/photos/a.jpg", "?uploads", S3Operation.CreateMultipartUpload },
        { "PUT", "/photos/a.jpg", "?partNumber=1&uploadId=u_1", S3Operation.UploadPart },
        { "GET", "/photos/a.jpg", "?response-content-type=text/plain", S3Operation.GetObject },
        { "GET", "/photos/a.jpg", "?uploadId=u_1", S3Operation.ListParts },
        { "POST", "/photos/a.jpg", "?uploadId=u_1", S3Operation.CompleteMultipartUpload },
        { "DELETE", "/photos/a.jpg", "?uploadId=u_1", S3Operation.AbortMultipartUpload },
    };

    [Theory]
    [MemberData(nameof(Dispatch))]
    public void Resolve_names_the_operation(string method, string path, string query, S3Operation expected)
    {
        var request = Request(method, path, query);
        var (bucket, key) = S3RequestParser.ResolveBucketAndKey(request, virtualHostBase: null);

        S3Router.Resolve(request, bucket, key).Should().Be(expected);
    }

    [Theory]
    [InlineData("PUT", "/")]
    [InlineData("POST", "/photos")]
    [InlineData("POST", "/photos/a.jpg")]
    public void A_method_no_operation_uses_is_MethodNotAllowed(string method, string path)
    {
        var request = Request(method, path, "");
        var (bucket, key) = S3RequestParser.ResolveBucketAndKey(request, virtualHostBase: null);

        var error = Assert.Throws<S3Exception>(() => S3Router.Resolve(request, bucket, key));

        error.Status.Should().Be(405);
        error.Code.Should().Be("MethodNotAllowed");
    }

    [Theory]
    [InlineData(S3Operation.ListBuckets, ApiScope.Ro)]
    [InlineData(S3Operation.GetObject, ApiScope.Ro)]
    [InlineData(S3Operation.HeadObject, ApiScope.Ro)]
    [InlineData(S3Operation.ListParts, ApiScope.Ro)]
    [InlineData(S3Operation.ListMultipartUploads, ApiScope.Ro)]
    [InlineData(S3Operation.GetBucketLocation, ApiScope.Ro)]
    [InlineData(S3Operation.CreateBucket, ApiScope.Rw)]
    [InlineData(S3Operation.DeleteBucket, ApiScope.Rw)]
    [InlineData(S3Operation.PutObject, ApiScope.Rw)]
    [InlineData(S3Operation.DeleteObjects, ApiScope.Rw)]
    [InlineData(S3Operation.UploadPart, ApiScope.Rw)]
    [InlineData(S3Operation.GetSubresource, ApiScope.Ro)]
    [InlineData(S3Operation.PutSubresource, ApiScope.Rw)]
    [InlineData(S3Operation.UploadPartCopy, ApiScope.Rw)]
    public void RequiredScope_asks_for_ro_to_read_and_rw_for_everything_else(S3Operation operation, ApiScope expected)
    {
        S3Router.RequiredScope(operation).Should().Be(expected);
    }

    [Theory]
    [InlineData("/", null, "")]
    [InlineData("/photos", "photos", "")]
    [InlineData("/photos/", "photos", "")]
    [InlineData("/photos/2025/a.jpg", "photos", "2025/a.jpg")]
    public void Path_style_takes_the_bucket_from_the_first_segment(string path, string? bucket, string key)
    {
        var (resolvedBucket, resolvedKey) = S3RequestParser.ResolveBucketAndKey(
            Request("GET", path, ""), virtualHostBase: null);

        resolvedBucket.Should().Be(bucket);
        resolvedKey.Should().Be(key);
    }

    [Fact]
    public void Virtual_host_style_takes_the_bucket_from_the_host_label()
    {
        var request = Request("GET", "/2025/a.jpg", "", host: "photos.s3.example.com");

        var (bucket, key) = S3RequestParser.ResolveBucketAndKey(request, "s3.example.com");

        bucket.Should().Be("photos");
        key.Should().Be("2025/a.jpg");
    }

    [Theory]
    [InlineData("s3.example.com", "s3.example.com")]      // the base itself addresses no bucket
    [InlineData("a.b.s3.example.com", "s3.example.com")]  // a dotted label is not a bucket
    [InlineData("photos.other.com", "s3.example.com")]    // a different base
    [InlineData("photos.s3.example.com", null)]           // virtual-host addressing switched off
    public void A_host_that_is_not_bucket_dot_base_stays_path_style(string host, string? virtualHostBase)
    {
        var request = Request("GET", "/2025/a.jpg", "", host);

        var (bucket, key) = S3RequestParser.ResolveBucketAndKey(request, virtualHostBase);

        bucket.Should().Be("2025");
        key.Should().Be("a.jpg");
    }

    /// <summary>The canonical URI comes off the raw target, still encoded — never off
    /// <c>HttpRequest.Path</c>, which the host has already decoded (DS §9.3).</summary>
    [Fact]
    public void RawPath_is_the_request_target_before_the_query_and_before_any_decoding()
    {
        var request = Request("GET", "/photos/a file.txt", "?x=1", rawTarget: "/photos/a%20file.txt?x=1");

        S3RequestParser.RawPath(request).Should().Be("/photos/a%20file.txt");
    }

    [Fact]
    public void RawPath_falls_back_to_re_encoding_the_decoded_path_when_there_is_no_raw_target()
    {
        var request = Request("GET", "/photos/a file.txt", "", rawTarget: "");

        S3RequestParser.RawPath(request).Should().Be("/photos/a%20file.txt");
    }

    /// <summary>A header sent twice is one comma-joined value in signing order, which is what the canonical
    /// headers block is built from.</summary>
    [Fact]
    public void Repeated_headers_are_joined_with_commas_in_the_order_sent()
    {
        var request = Request("GET", "/", "");
        request.Headers["x-amz-meta-tag"] = new Microsoft.Extensions.Primitives.StringValues(["one", "two"]);

        var view = S3RequestParser.CreateView(request);

        view.Header("x-amz-meta-tag").Should().Be("one,two");
    }

    private static HttpRequest Request(
        string method,
        string path,
        string query,
        string host = "localhost",
        string? rawTarget = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        http.Request.Host = new HostString(host);
        http.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget ?? path + query;
        return http.Request;
    }
}
