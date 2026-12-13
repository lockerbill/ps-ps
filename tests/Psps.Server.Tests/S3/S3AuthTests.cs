using System.Net;
using System.Xml.Linq;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;

namespace Psps.Server.Tests.S3;

/// <summary>How the router answers a request whose signature it cannot accept (DS §9.3, FS §14.3). S3 uses
/// 403 for every authentication failure, and the body is XML with the closest standard <c>Code</c>.</summary>
public sealed class S3AuthTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private string _accessKeyId = "";
    private string _secret = "";

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);
        (_accessKeyId, _secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task An_unsigned_request_is_403_AccessDenied_xml()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");

        using var response = await raw.GetAsync("/", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        var error = await ReadErrorAsync(response, ct);
        Code(error).Should().Be("AccessDenied");
        error.Element("RequestId")!.Value.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_bad_signature_is_SignatureDoesNotMatch_and_shows_what_was_signed_but_never_the_secret()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory, HttpMethod.Get, "/", _accessKeyId, _secret, forcedSignature: new string('a', 64));

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync(ct);
        body.Should().NotContain(_secret);

        var error = XDocument.Parse(body).Root!;
        Code(error).Should().Be("SignatureDoesNotMatch");
        error.Element("StringToSign")!.Value.Should().StartWith("AWS4-HMAC-SHA256\n");
        error.Element("CanonicalRequest")!.Value.Should().StartWith("GET\n/\n");
        error.Element("AWSAccessKeyId")!.Value.Should().Be(_accessKeyId);
        error.Element("SignatureProvided")!.Value.Should().Be(new string('a', 64));
        error.Element("StringToSignBytes")!.Value.Should().MatchRegex("^[0-9a-f]{2}( [0-9a-f]{2})+$");
    }

    [Fact]
    public async Task An_unknown_access_key_id_is_InvalidAccessKeyId()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/", "PSPSAAAAAAAAAAAAAAAA", _secret);

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Code(await ReadErrorAsync(response, ct)).Should().Be("InvalidAccessKeyId");
    }

    [Fact]
    public async Task A_revoked_credential_is_InvalidAccessKeyId()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro, "revoke-me");

        using var admin = _factory.CreateClient();
        using var list = await admin.GetAsync("/v1/auth/s3", ct);
        var credentials = System.Text.Json.JsonDocument.Parse(await list.Content.ReadAsStringAsync(ct));
        var id = credentials.RootElement.EnumerateArray()
            .First(c => c.GetProperty("accessKeyId").GetString() == accessKeyId)
            .GetProperty("id").GetString();
        using var revoke = await admin.DeleteAsync($"/v1/auth/s3/{id}", ct);
        revoke.IsSuccessStatusCode.Should().BeTrue();

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/", accessKeyId, secret);
        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Code(await ReadErrorAsync(response, ct)).Should().Be("InvalidAccessKeyId");
    }

    [Fact]
    public async Task A_presigned_get_of_the_bucket_list_works()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");

        var url = S3TestClient.Presigned(_factory, HttpMethod.Get, "/", _accessKeyId, _secret);
        using var response = await raw.GetAsync(url, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(ct);
        body.Should().Contain("ListAllMyBucketsResult");
    }

    [Fact]
    public async Task A_presigned_url_whose_expiry_has_passed_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");

        var url = S3TestClient.Presigned(
            _factory, HttpMethod.Get, "/", _accessKeyId, _secret, expires: 1, now: DateTimeOffset.UtcNow.AddMinutes(-10));
        using var response = await raw.GetAsync(url, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var error = await ReadErrorAsync(response, ct);
        Code(error).Should().Be("AccessDenied");
        error.Element("Message")!.Value.Should().Contain("expired");
    }

    /// <summary>Routing order: the REST routes win on the paths they define, and everything else — including
    /// a <c>/v1</c>-shaped path with no REST route behind it — falls through to the S3 router, which answers
    /// in XML. <c>v1</c> is a reserved volume name, so the answer is <c>NoSuchBucket</c>, never a REST
    /// 404 envelope.</summary>
    [Fact]
    public async Task A_rest_looking_path_with_no_rest_route_falls_through_to_the_s3_router()
    {
        var ct = TestContext.Current.CancellationToken;
        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(_factory, HttpMethod.Get, "/v1/nope", _accessKeyId, _secret);

        using var response = await raw.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        Code(await ReadErrorAsync(response, ct)).Should().Be("NoSuchBucket");
    }

    /// <summary>The canonical URI is the raw request target, not Kestrel's decoded path (DS §9.3): a key
    /// with a space, a literal percent or a non-ASCII character must still verify. Writing it and reading it
    /// back proves both halves — the signature was accepted, and the key the server resolved is the key the
    /// client meant.</summary>
    [Theory]
    [InlineData("a file.txt")]
    [InlineData("100%-done.txt")]
    [InlineData("caffè+bar.txt")]
    public async Task A_key_that_has_to_be_percent_encoded_still_verifies(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        using var s3 = S3TestClient.Create(_factory, _accessKeyId, _secret);
        await s3.PutBucketAsync("encoded", ct);
        var body = "encoded content"u8.ToArray();

        var put = await s3.PutObjectAsync(
            new PutObjectRequest { BucketName = "encoded", Key = key, InputStream = new MemoryStream(body) },
            ct);
        put.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        using var got = await s3.GetObjectAsync("encoded", key, ct);
        using var buffer = new MemoryStream();
        await got.ResponseStream.CopyToAsync(buffer, ct);
        buffer.ToArray().Should().Equal(body);
    }

    private static string Code(XElement error) => error.Element("Code")!.Value;

    private static async Task<XElement> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct) =>
        XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Root!;
}
