using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Range and conditional-GET handling on <c>GET /v1/files/content</c> (task-6-brief.md; FS §6.3).</summary>
public sealed class RangeAndConditionalTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Range_header_returns_206_with_correct_bytes_and_content_range()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(100);
        using (await client.PutContentAsync("/vol/range.bin", payload, ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/range.bin"));
        request.Headers.Range = new RangeHeaderValue(10, 19);
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        bytes.Should().Equal(payload.Skip(10).Take(10));

        var contentRange = response.Content.Headers.ContentRange!;
        contentRange.From.Should().Be(10);
        contentRange.To.Should().Be(19);
        contentRange.Length.Should().Be(payload.Length);
    }

    [Fact]
    public async Task Range_suffix_returns_last_n_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(100);
        using (await client.PutContentAsync("/vol/suffix-range.bin", payload, ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/suffix-range.bin"));
        request.Headers.Range = new RangeHeaderValue(null, 5);
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        bytes.Should().Equal(payload[^5..]);

        var contentRange = response.Content.Headers.ContentRange!;
        contentRange.From.Should().Be(95);
        contentRange.To.Should().Be(99);
        contentRange.Length.Should().Be(payload.Length);
    }

    [Fact]
    public async Task Range_beyond_size_returns_416_with_content_range()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(50);
        using (await client.PutContentAsync("/vol/range-overflow.bin", payload, ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/range-overflow.bin"));
        request.Headers.Range = new RangeHeaderValue(payload.Length, null);
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be((HttpStatusCode)416);
        var contentRange = response.Content.Headers.ContentRange!;
        contentRange.HasRange.Should().BeFalse();
        contentRange.HasLength.Should().BeTrue();
        contentRange.Length.Should().Be(payload.Length);
    }

    [Fact]
    public async Task Malformed_range_header_is_ignored_and_returns_full_body()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(50);
        using (await client.PutContentAsync("/vol/malformed-range.bin", payload, ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/malformed-range.bin"));
        request.Headers.TryAddWithoutValidation("Range", "pages=1");
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        bytes.Should().Equal(payload);
    }

    [Fact]
    public async Task If_none_match_with_etag_returns_304()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using var putResponse = await client.PutContentAsync("/vol/inm.bin", TestData.RandomBytes(64), ct: ct);
        var etag = putResponse.Headers.ETag!;

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/inm.bin"));
        request.Headers.IfNoneMatch.Add(etag);
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task If_modified_since_after_mtime_returns_304()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/ims.bin", TestData.RandomBytes(64), ct: ct)) { }

        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/vol/ims.bin"));
        request.Headers.IfModifiedSince = DateTimeOffset.UtcNow.AddMinutes(1);
        using var response = await client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }
}
