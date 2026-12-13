using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Path validation (task-6-brief.md; FS §3.1, ADR-0010; <c>VirtualPath.Parse</c>/<c>PathRules</c>):
/// every failure here maps to <c>400 InvalidPath</c> or <c>400 Validation</c>, and the response's
/// <c>X-Request-Id</c> header always matches the envelope's <c>requestId</c> field (FS §15).</summary>
public sealed class PathValidationTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Put_to_top_level_path_returns_400_invalid_path_with_matching_request_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var requestId = "test-req-" + Guid.NewGuid().ToString("N");

        using var response = await client.PutContentAsync(
            "/x.txt",
            TestData.RandomBytes(16),
            req => req.Headers.Add("X-Request-Id", requestId),
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.GetValues("X-Request-Id").Should().ContainSingle().Which.Should().Be(requestId);

        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("InvalidPath");
        envelope.RequestId.Should().Be(requestId);
    }

    [Fact]
    public async Task Post_folder_with_reserved_volume_name_returns_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/folders", new { path = "/v1/sub" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("InvalidPath");
    }

    [Fact]
    public async Task Post_folder_with_dot_segment_returns_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/./sub" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("InvalidPath");
    }

    [Fact]
    public async Task Post_folder_with_invalid_volume_name_returns_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/folders", new { path = "/UPPER/sub" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("InvalidPath");
    }

    [Fact]
    public async Task Get_files_without_path_query_returns_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/files", ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
    }
}
