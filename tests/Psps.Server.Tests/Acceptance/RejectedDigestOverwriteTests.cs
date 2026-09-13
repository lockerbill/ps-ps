using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>IP M6's last acceptance criterion: an overwrite the server REFUSES on the digest the client sent
/// leaves the previous content exactly where it was — and, because the check happens while the bytes arrive
/// and therefore before DS §6.1 step 8, it leaves the trash EMPTY too. A rejected write that quietly filed
/// the old content away would be a surprise the client was never told about.
///
/// <para>Both doors are checked: S3 <c>Content-MD5</c> (400 <c>BadDigest</c>, FS §14.2) and the REST
/// <c>X-Psps-Sha256</c> header (422 <c>ChecksumMismatch</c>, FS §15). The S3 half needs a hand-signed request
/// — the SDK computes <c>Content-MD5</c> itself and will not send a wrong one — which is why this class runs
/// on a Kestrel factory.</para></summary>
public sealed class RejectedDigestOverwriteTests : IAsyncLifetime
{
    private const string Bucket = "digest";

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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_s3_overwrite_with_a_wrong_content_md5_is_BadDigest_and_trashes_nothing()
    {
        var original = "the content the client thought it was protecting"u8.ToArray();

        var stored = await _s3.PutObjectAsync(
            new PutObjectRequest { BucketName = Bucket, Key = "kept.bin", InputStream = new MemoryStream(original) },
            Ct);
        stored.HttpStatusCode.Should().Be(HttpStatusCode.OK);

        var replacement = "the replacement that never arrives"u8.ToArray();
        var wrongMd5 = Convert.ToBase64String(MD5.HashData("something else"u8.ToArray()));

        using var raw = _factory.CreateClient(token: "");
        using var request = S3TestClient.Signed(
            _factory,
            HttpMethod.Put,
            $"/{Bucket}/kept.bin",
            _accessKeyId,
            _secret,
            payloadHash: Convert.ToHexStringLower(SHA256.HashData(replacement)));
        request.Content = new ByteArrayContent(replacement);
        request.Content.Headers.TryAddWithoutValidation("Content-MD5", wrongMd5);

        using (var refused = await raw.SendAsync(request, Ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await S3ErrorCodeAsync(refused)).Should().Be("BadDigest");
        }

        using (var got = await _s3.GetObjectAsync(Bucket, "kept.bin", Ct))
        {
            using var buffer = new MemoryStream();
            await got.ResponseStream.CopyToAsync(buffer, Ct);
            buffer.ToArray().Should().Equal(original, "a refused write changes nothing");
            got.ETag.Should().Be(stored.ETag);
        }

        (await TrashItemsAsync()).Should().BeEmpty("the digest is checked as the bytes arrive, before anything is trashed");
    }

    [Fact]
    public async Task A_rest_overwrite_with_a_wrong_sha256_is_ChecksumMismatch_and_trashes_nothing()
    {
        var original = TestData.RandomBytes(2048, seed: 9071);
        var replacement = TestData.RandomBytes(3072, seed: 9072);
        var wrongSha = Convert.ToHexStringLower(SHA256.HashData("something else"u8.ToArray()));

        using var client = _factory.CreateClient();

        using (var first = await client.PutContentAsync("/vol/kept.bin", original, ct: Ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var refused = await client.PutContentAsync(
            "/vol/kept.bin",
            replacement,
            request => request.Headers.TryAddWithoutValidation("X-Psps-Sha256", wrongSha),
            Ct))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await Envelope.ReadAsync(refused, Ct)).Code.Should().Be("ChecksumMismatch");
        }

        (await client.GetBytesAsync("/vol/kept.bin", Ct)).Should().Equal(original);

        using (var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/kept.bin"), Ct))
        {
            stat.StatusCode.Should().Be(HttpStatusCode.OK);
            var node = await stat.JsonAsync(Ct);
            node.GetProperty("size").GetInt64().Should().Be(original.Length);
            node.GetProperty("sha256").GetString()
                .Should().Be(Convert.ToHexStringLower(SHA256.HashData(original)), "the node still points at the original content");
        }

        (await TrashItemsAsync()).Should().BeEmpty("the digest is checked as the bytes arrive, before anything is trashed");
    }

    private async Task<List<JsonElement>> TrashItemsAsync()
    {
        using var rest = _factory.CreateClient();
        using var response = await rest.GetAsync("/v1/trash?limit=100", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()];
    }

    private static async Task<string?> S3ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        var start = body.IndexOf("<Code>", StringComparison.Ordinal);
        var end = body.IndexOf("</Code>", StringComparison.Ordinal);
        return start < 0 || end < 0 ? null : body[(start + "<Code>".Length)..end];
    }
}
