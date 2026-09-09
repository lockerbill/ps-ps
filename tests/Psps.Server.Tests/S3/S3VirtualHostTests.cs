using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;

namespace Psps.Server.Tests.S3;

/// <summary>Virtual-hosted addressing (FS §18, DS §9.3) and presigned URLs, end to end. With
/// <c>s3.virtualHostBase</c> set, <c>photos.s3.test</c> addresses the bucket <c>photos</c> and the path is
/// the key on its own; the bare base name still addresses path-style. Both styles are signed over the
/// <c>Host</c> header the client actually sent, which is why these are hand-signed: the request reaches the
/// listener over its loopback address but signs (and sends) the bucket's own name.</summary>
public sealed class S3VirtualHostTests : IAsyncLifetime
{
    private const string VirtualHostBase = "s3.test";
    private const string BucketHost = "photos." + VirtualHostBase;

    private PspsFactory _factory = null!;
    private AmazonS3Client _s3 = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["S3:VirtualHostBase"] = VirtualHostBase;
        });

        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);

        // The SDK reaches the server over its loopback address, which is not under the virtual-host base, so
        // its own requests stay path-style — that is what sets the fixtures up for the hand-signed ones.
        _s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);
        await _s3.PutBucketAsync("photos", TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _s3.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_bucket_labelled_host_lists_that_bucket_from_the_root_path()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = "photos", Key = "a.txt", ContentBody = "hello" }, ct);

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/", _accessKeyId, _secret, hostOverride: BucketHost);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var listing = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        listing.Name.LocalName.Should().Be("ListBucketResult");
        Value(listing, "Name").Should().Be("photos");
        listing.Elements().Where(e => e.Name.LocalName == "Contents").Should().ContainSingle();
    }

    [Fact]
    public async Task A_bucket_labelled_host_puts_the_object_under_that_bucket()
    {
        var ct = TestContext.Current.CancellationToken;
        var body = Encoding.UTF8.GetBytes("virtual host");

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Put,
            "/hosted.txt",
            _accessKeyId,
            _secret,
            payloadHash: Convert.ToHexStringLower(SHA256.HashData(body)),
            hostOverride: BucketHost);
        request.Content = new ByteArrayContent(body);

        using var response = await raw.SendAsync(request, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Read back path-style: the object landed at /photos/hosted.txt, not at a bucket called hosted.txt.
        using var read = await _s3.GetObjectAsync("photos", "hosted.txt", ct);
        using var reader = new StreamReader(read.ResponseStream);
        (await reader.ReadToEndAsync(ct)).Should().Be("virtual host");
    }

    /// <summary>The base name with no label in front of it is not a bucket, so the request is path-style and
    /// the first path segment is the bucket again.</summary>
    [Fact]
    public async Task The_bare_base_host_is_still_path_style()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/photos", _accessKeyId, _secret, hostOverride: VirtualHostBase);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var listing = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        Value(listing, "Name").Should().Be("photos");
    }

    /// <summary>A dotted label is not a bucket either (DS §9.3), so <c>a.b.s3.test</c> addresses the root and
    /// the request is read path-style — here, as a bucket list.</summary>
    [Fact]
    public async Task A_dotted_label_addresses_no_bucket()
    {
        var ct = TestContext.Current.CancellationToken;

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/", _accessKeyId, _secret, hostOverride: "a.b." + VirtualHostBase);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var listing = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
        listing.Name.LocalName.Should().Be("ListAllMyBucketsResult");
    }

    /// <summary>A presigned download: the URL the SDK mints carries the whole signature in its query, so it
    /// is fetched by a plain client that sends no headers of its own.</summary>
    [Fact]
    public async Task A_presigned_get_from_the_sdk_downloads_the_object()
    {
        var ct = TestContext.Current.CancellationToken;
        await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = "photos", Key = "signed.txt", ContentBody = "presigned body" }, ct);

        var url = await _s3.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = "photos",
            Key = "signed.txt",
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(5),

            // The presigner mints an https:// URL from the service endpoint whatever the client's own
            // UseHttp says; the test listener speaks plain HTTP.
            Protocol = Protocol.HTTP,
        });

        using var plain = new HttpClient();
        using var response = await plain.GetAsync(url, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(ct)).Should().Be("presigned body");
    }

    [Fact]
    public async Task A_presigned_put_from_the_sdk_uploads_the_object()
    {
        var ct = TestContext.Current.CancellationToken;

        var url = await _s3.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = "photos",
            Key = "uploaded.txt",
            Verb = HttpVerb.PUT,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Protocol = Protocol.HTTP,
        });

        using var plain = new HttpClient();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("uploaded by link"));
        using var response = await plain.PutAsync(url, content, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var read = await _s3.GetObjectAsync("photos", "uploaded.txt", ct);
        using var reader = new StreamReader(read.ResponseStream);
        (await reader.ReadToEndAsync(ct)).Should().Be("uploaded by link");
    }

    private static string? Value(XElement root, string name) =>
        root.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
}
