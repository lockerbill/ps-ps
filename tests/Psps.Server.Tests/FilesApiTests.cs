using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Single-shot upload/download (task-6-brief.md "Files"; FS §6.1, §6.3, §6.4). Conditional GET and
/// Range requests live in <see cref="RangeAndConditionalTests"/>; path-validation-specific 400s live in
/// <see cref="PathValidationTests"/>.</summary>
public sealed class FilesApiTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Put_then_get_round_trips_bytes_and_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(100 * 1024);
        var expectedEtag = $"\"{Convert.ToHexStringLower(MD5.HashData(payload))}\"";
        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

        using var putResponse = await client.PutContentAsync(
            "/vol/round-trip.bin",
            payload,
            req => req.Content!.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream"),
            ct);

        putResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        putResponse.Headers.ETag!.Tag.Should().Be(expectedEtag);
        putResponse.Headers.GetValues("X-Psps-Sha256").Should().ContainSingle().Which.Should().Be(expectedSha256);
        putResponse.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");

        using var getResponse = await client.GetAsync(HttpExtensions.ContentUri("/vol/round-trip.bin"), ct);
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var bytes = await getResponse.Content.ReadAsByteArrayAsync(ct);
        bytes.Should().Equal(payload);

        getResponse.Content.Headers.ContentLength.Should().Be(payload.Length);
        getResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        getResponse.Content.Headers.LastModified.Should().NotBeNull();
        getResponse.Headers.ETag!.Tag.Should().Be(expectedEtag);
        getResponse.Headers.AcceptRanges.Should().Contain("bytes");
        getResponse.Headers.GetValues("X-Psps-Sha256").Should().ContainSingle().Which.Should().Be(expectedSha256);
        getResponse.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");
    }

    [Fact]
    public async Task Head_returns_same_headers_and_empty_body()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(4096);
        using (await client.PutContentAsync("/vol/head-me.bin", payload, ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Head, HttpExtensions.ContentUri("/vol/head-me.bin"));
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(payload.Length);
        response.Headers.ETag.Should().NotBeNull();
        response.Content.Headers.LastModified.Should().NotBeNull();
        response.Headers.AcceptRanges.Should().Contain("bytes");
        response.Headers.Contains("X-Psps-Sha256").Should().BeTrue();

        var body = await response.Content.ReadAsByteArrayAsync(ct);
        body.Should().BeEmpty();
    }

    [Fact]
    public async Task Put_without_content_length_returns_411_length_required()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Put, HttpExtensions.ContentUri("/vol/chunked.bin"))
        {
            Content = new NoLengthContent(TestData.RandomBytes(16)),
        };

        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be((HttpStatusCode)411);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("LengthRequired");
    }

    [Fact]
    public async Task Put_with_wrong_sha256_returns_422_and_leaves_nothing_on_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(2048);
        var wrongSha256 = new string('0', 64);

        using var response = await client.PutContentAsync(
            "/vol/bad-checksum.bin",
            payload,
            req => req.Headers.Add("X-Psps-Sha256", wrongSha256),
            ct);

        response.StatusCode.Should().Be((HttpStatusCode)422);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("ChecksumMismatch");

        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        if (Directory.Exists(providerRoot))
        {
            Directory.EnumerateFiles(providerRoot, "*", SearchOption.AllDirectories)
                .Should().NotContain(f => Path.GetFileName(f).StartsWith(".psps-upload-", StringComparison.Ordinal));
        }

        using var statResponse = await client.GetAsync(HttpExtensions.StatUri("/vol/bad-checksum.bin"), ct);
        statResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Put_with_if_none_match_star_on_existing_returns_412()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/exists.bin", TestData.RandomBytes(64), ct: ct)) { }

        using var response = await client.PutContentAsync(
            "/vol/exists.bin",
            TestData.RandomBytes(64, seed: 7),
            req => req.Headers.IfNoneMatch.Add(System.Net.Http.Headers.EntityTagHeaderValue.Any),
            ct);

        response.StatusCode.Should().Be((HttpStatusCode)412);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("PreconditionFailed");
    }

    [Fact]
    public async Task Overwrite_put_replaces_bytes_and_removes_old_file()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var original = TestData.RandomBytes(512, seed: 1);
        var replacement = TestData.RandomBytes(512, seed: 2);

        using (await client.PutContentAsync("/vol/overwrite-me.bin", original, ct: ct)) { }
        using var putResponse = await client.PutContentAsync("/vol/overwrite-me.bin", replacement, ct: ct);

        putResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var bytes = await client.GetBytesAsync("/vol/overwrite-me.bin", ct);
        bytes.Should().Equal(replacement);

        var osPath = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "overwrite-me.bin");
        File.ReadAllBytes(osPath).Should().Equal(replacement);

        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        Directory.EnumerateFiles(providerRoot, "*", SearchOption.AllDirectories)
            .Should().NotContain(f => Path.GetFileName(f).StartsWith(".psps-upload-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Put_honours_x_psps_mtime_header()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var mtime = new DateTimeOffset(2024, 5, 17, 10, 30, 0, TimeSpan.Zero);

        using var response = await client.PutContentAsync(
            "/vol/mtime.bin",
            TestData.RandomBytes(32),
            req => req.Headers.Add("X-Psps-Mtime", mtime.ToString("O")),
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.JsonAsync(ct);
        var modifiedAt = json.GetProperty("modifiedAt").GetDateTimeOffset();
        modifiedAt.Should().Be(mtime);
    }

    [Fact]
    public async Task Put_with_unknown_partition_header_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PutContentAsync(
            "/vol/nowhere.bin",
            TestData.RandomBytes(16),
            req => req.Headers.Add("X-Psps-Partition", "does-not-exist"),
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("NotFound");
    }

    [Fact]
    public async Task Mirror_invariant_file_bytes_match_provider_tree()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(8192);

        using (await client.PutContentAsync("/photos/2025/a.jpg", payload, ct: ct)) { }

        var osPath = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "photos", "2025", "a.jpg");
        File.Exists(osPath).Should().BeTrue();
        File.ReadAllBytes(osPath).Should().Equal(payload);
    }

    /// <summary>A body with no declared length and no chunking framing either — <c>TryComputeLength</c>
    /// returning false is exactly what makes <c>HttpContext.Request.ContentLength</c> null server-side,
    /// which is what triggers the 411 (FS §6.1).</summary>
    private sealed class NoLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
