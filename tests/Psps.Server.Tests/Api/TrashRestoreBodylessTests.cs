using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/trash/{id}/restore</c> with nothing in it (FS §7, carried from the M7 close-out).
/// The body is entirely optional — its only fields are <c>toPath</c> and <c>overwrite</c>, both with
/// defaults — so "put it back where it was" is a request with no body at all, which is what <c>curl -X
/// POST</c> and most HTTP clients send. It used to miss the route's JSON binding, fall through to the S3
/// catch-all and come back as an S3 XML error, which is unusable to a REST caller.</summary>
public sealed class TrashRestoreBodylessTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_restore_with_no_body_and_no_content_type_puts_the_file_back()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        var id = await TrashedEntryAsync(client, "/vol/bodyless/a.txt");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/trash/{id}/restore");
        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the body was: {0}", await response.Content.ReadAsStringAsync(Ct));
        var json = await response.JsonAsync(Ct);
        json.GetProperty("path").GetString().Should().Be("/vol/bodyless/a.txt");

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/bodyless/a.txt"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The same request with an explicit empty JSON object, which is what a typed client sends.</summary>
    [Fact]
    public async Task A_restore_with_an_empty_json_object_puts_the_file_back()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        var id = await TrashedEntryAsync(client, "/vol/bodyless/b.txt");

        using var response = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.JsonAsync(Ct)).GetProperty("path").GetString().Should().Be("/vol/bodyless/b.txt");
    }

    /// <summary>A body that IS sent still means what it says: the optional binding must not swallow it.</summary>
    [Fact]
    public async Task A_restore_that_names_a_destination_still_honours_it()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        var id = await TrashedEntryAsync(client, "/vol/bodyless/c.txt");

        using var response = await client.PostAsJsonAsync(
            $"/v1/trash/{id}/restore", new { toPath = "/vol/bodyless/moved.txt" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.JsonAsync(Ct)).GetProperty("path").GetString().Should().Be("/vol/bodyless/moved.txt");
    }

    /// <summary>A body sent under the wrong content type is the caller's mistake, and answering it with the
    /// REST envelope is the only safe reading: dropping it silently would restore the entry to its ORIGINAL
    /// path, which is exactly what the <c>toPath</c> in that body asked not to happen.</summary>
    [Fact]
    public async Task A_restore_body_under_a_non_json_content_type_is_refused_rather_than_dropped()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        var id = await TrashedEntryAsync(client, "/vol/bodyless/d.txt");

        using var content = new StringContent(
            "{\"toPath\":\"/vol/bodyless/d-moved.txt\"}", System.Text.Encoding.UTF8, "text/plain");
        using var response = await client.PostAsync($"/v1/trash/{id}/restore", content, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Validation");

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/bodyless/d.txt"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound, "the refused request restored nothing");
    }

    /// <summary>Uploads <paramref name="path"/>, deletes it, and returns the id of the trash entry that
    /// deletion made.</summary>
    private async Task<string> TrashedEntryAsync(HttpClient client, string path)
    {
        using (var put = await client.PutContentAsync(path, TestData.RandomBytes(32, seed: 811), ct: Ct))
        {
            put.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);
        }

        using (var deleted = await client.DeleteAsync("/v1/files?path=" + Uri.EscapeDataString(path), Ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var list = await client.GetAsync(
            "/v1/trash?pathPrefix=" + Uri.EscapeDataString(path[..path.LastIndexOf('/')]) + "&limit=100", Ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK);

        var entries = (await list.JsonAsync(Ct)).GetProperty("items").EnumerateArray();
        return entries
            .Single(e => e.GetProperty("originalPath").GetString() == path)
            .GetProperty("id").GetString()!;
    }
}
