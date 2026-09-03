using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>POST /v1/folders</c> and <c>GET /v1/files</c> listing/paging (task-6-brief.md; FS §3.3, §13).</summary>
public sealed class FoldersAndListingTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Post_folders_creates_folder_and_parents_returns_201()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/a/b" }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        using var parentList = await client.GetAsync(HttpExtensions.ListUri("/vol"), ct);
        parentList.StatusCode.Should().Be(HttpStatusCode.OK);
        var parentJson = await parentList.JsonAsync(ct);
        parentJson.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString())
            .Should().Contain("a");
    }

    [Fact]
    public async Task Post_folders_idempotent_returns_200_on_second_call()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/idempotent" }, ct)) { }
        using var second = await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/idempotent" }, ct);

        second.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task List_shows_created_folder_as_child()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/a/b" }, ct)) { }

        using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/a"), ct);
        var json = await response.JsonAsync(ct);
        var items = json.GetProperty("items").EnumerateArray().ToList();

        items.Should().ContainSingle();
        items[0].GetProperty("name").GetString().Should().Be("b");
        items[0].GetProperty("kind").GetString().Should().Be("folder");
    }

    [Fact]
    public async Task List_paginates_with_cursor_in_byte_order()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // Ordinal ('B' = 0x42 sorts before 'a' = 0x61) byte order (CLAUDE.md "ordinal string comparison").
        var names = new[] { "B.txt", "a.txt", "c.txt", "d.txt", "e.txt" };
        foreach (var name in names)
        {
            using var upload = await client.PutContentAsync($"/vol/list/{name}", TestData.RandomBytes(8), ct: ct);
            upload.EnsureSuccessStatusCode();
        }

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;

        do
        {
            using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/list", limit: 2, cursor: cursor), ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await response.JsonAsync(ct);
            seen.AddRange(json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!));
            cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : json.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null);

        pages.Should().Be(3);
        seen.Should().Equal(names);
    }

    [Fact]
    public async Task List_recursive_returns_full_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/rec/top.txt", TestData.RandomBytes(8), ct: ct)) { }
        using (await client.PutContentAsync("/vol/rec/sub/nested.txt", TestData.RandomBytes(8), ct: ct)) { }

        using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/rec", recursive: true), ct);
        var json = await response.JsonAsync(ct);
        var paths = json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("path").GetString()).ToList();

        paths.Should().Contain("/vol/rec/top.txt");
        paths.Should().Contain("/vol/rec/sub");
        paths.Should().Contain("/vol/rec/sub/nested.txt");
    }

    [Fact]
    public async Task List_with_invalid_cursor_returns_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/cursor-test" }, ct)) { }

        using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/cursor-test", cursor: "!!!"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
    }

    [Fact]
    public async Task List_a_file_path_returns_409_conflict()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/afile.txt", TestData.RandomBytes(8), ct: ct)) { }

        using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/afile.txt"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Conflict");
    }

    [Fact]
    public async Task List_missing_folder_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(HttpExtensions.ListUri("/vol/does-not-exist"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("NotFound");
    }
}
