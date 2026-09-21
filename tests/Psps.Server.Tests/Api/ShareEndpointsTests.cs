using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Domain;
using Psps.Core.Time;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST</c>/<c>GET</c>/<c>DELETE /v1/shares</c> (FS §10, §13). The public
/// <c>/s/{token}</c> half lives in <see cref="SharePublicEndpointTests"/>.</summary>
public sealed class ShareEndpointsTests : IAsyncLifetime
{
    private const string PublicUrl = "https://files.example";

    private PspsFactory _factory = null!;
    private string _rwToken = null!;

    // Starts at the real clock, so every OTHER test in this class — which compares a server timestamp
    // against its own DateTimeOffset.UtcNow — sees no difference; only the revoke-idempotency test below
    // advances it.
    private readonly FakeClock _clock = new();

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = PublicUrl;
            o.ConfigureServices = services => services.AddSingleton<IClock>(_clock);
        });
        _rwToken = await _factory.CreateKeyAsync(ApiScope.Rw);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_with_expiresIn_returns_the_share_and_its_one_time_url()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/created.bin", ct);

        using var response = await CreateShareAsync(client, new { path = "/vol/created.bin", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.JsonAsync(ct);
        json.GetProperty("id").GetString().Should().StartWith("sh_");
        json.GetProperty("path").GetString().Should().Be("/vol/created.bin");
        json.GetProperty("hasPassword").GetBoolean().Should().BeFalse();
        json.GetProperty("expiresAt").GetDateTimeOffset()
            .Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));

        var url = json.GetProperty("url").GetString()!;
        url.Should().StartWith(PublicUrl + "/s/");
        var token = url[(PublicUrl.Length + "/s/".Length)..];
        Regex.IsMatch(token, "^[A-Za-z0-9_-]{43}$").Should().BeTrue($"'{token}' should be a 43-character base64url token");
    }

    [Fact]
    public async Task Create_with_expiresAt_uses_that_instant()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/expires-at.bin", ct);

        var expiresAt = DateTimeOffset.UtcNow.AddDays(3);
        using var response = await CreateShareAsync(
            client,
            new { path = "/vol/expires-at.bin", expiresAt = expiresAt.ToString("O") },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.JsonAsync(ct);
        json.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(expiresAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Create_with_both_expiry_fields_is_400_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/both.bin", ct);

        using var response = await CreateShareAsync(
            client,
            new { path = "/vol/both.bin", expiresIn = "P7D", expiresAt = "2030-01-01T00:00:00Z" },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Create_with_neither_expiry_field_is_400_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/neither.bin", ct);

        using var response = await CreateShareAsync(client, new { path = "/vol/neither.bin" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Create_with_maxDownloads_zero_is_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/zero-downloads.bin", ct);

        using var response = await CreateShareAsync(
            client,
            new { path = "/vol/zero-downloads.bin", expiresIn = "P7D", maxDownloads = 0 },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Create_over_a_folder_is_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        using (await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/a-folder" }, PspsJsonOptions.Web, ct)) { }

        using var response = await CreateShareAsync(client, new { path = "/vol/a-folder", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Be("only files can be shared");
    }

    [Fact]
    public async Task Create_over_an_unknown_path_is_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();

        using var response = await CreateShareAsync(client, new { path = "/vol/nothing-here.bin", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("NotFound");
    }

    [Fact]
    public async Task Create_with_a_read_only_key_is_403()
    {
        var ct = TestContext.Current.CancellationToken;
        using var writer = RwClient();
        await UploadAsync(writer, "/vol/ro-key.bin", ct);

        using var reader = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Ro));
        using var response = await CreateShareAsync(reader, new { path = "/vol/ro-key.bin", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Create_with_no_key_is_401()
    {
        var ct = TestContext.Current.CancellationToken;
        using var anonymous = _factory.CreateClient("");

        using var response = await CreateShareAsync(anonymous, new { path = "/vol/anything.bin", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task List_returns_shares_newest_first_and_never_a_token_or_a_url()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/listed-1.bin", ct);
        await UploadAsync(client, "/vol/listed-2.bin", ct);

        var first = await CreateAndReadAsync(client, "/vol/listed-1.bin", ct);
        var second = await CreateAndReadAsync(client, "/vol/listed-2.bin", ct);

        using var response = await client.GetAsync("/v1/shares", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var items = (await response.JsonAsync(ct)).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => i.GetProperty("id").GetString()).Should().Equal(second.Id, first.Id);

        var newest = items[0];
        newest.GetProperty("state").GetString().Should().Be("active");
        newest.GetProperty("downloads").GetInt32().Should().Be(0);
        newest.GetProperty("path").GetString().Should().Be("/vol/listed-2.bin");
        newest.GetProperty("nodeId").GetString().Should().StartWith("n_");
        newest.GetProperty("hasPassword").GetBoolean().Should().BeFalse();

        foreach (var item in items)
        {
            foreach (var property in item.EnumerateObject())
            {
                property.Name.Should().NotContainEquivalentOf("token");
                property.Name.Should().NotContainEquivalentOf("url");
            }
        }
    }

    [Fact]
    public async Task List_pages_with_limit_and_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/paged-1.bin", ct);
        await UploadAsync(client, "/vol/paged-2.bin", ct);
        var first = await CreateAndReadAsync(client, "/vol/paged-1.bin", ct);
        var second = await CreateAndReadAsync(client, "/vol/paged-2.bin", ct);

        using var page1 = await client.GetAsync("/v1/shares?limit=1", ct);
        var json1 = await page1.JsonAsync(ct);
        json1.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Equal(second.Id);
        var cursor = json1.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNullOrEmpty();

        using var page2 = await client.GetAsync($"/v1/shares?limit=1&cursor={Uri.EscapeDataString(cursor!)}", ct);
        var json2 = await page2.JsonAsync(ct);
        json2.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Equal(first.Id);
    }

    [Fact]
    public async Task Revoke_is_idempotent_and_an_unknown_id_is_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/revoked.bin", ct);
        var created = await CreateAndReadAsync(client, "/vol/revoked.bin", ct);

        using var first = await client.DeleteAsync($"/v1/shares/{created.Id}", ct);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstJson = await first.JsonAsync(ct);
        firstJson.GetProperty("state").GetString().Should().Be("revoked");
        var revokedAt = firstJson.GetProperty("revokedAt").GetDateTimeOffset();

        // Long enough that a re-stamped revoked_at would be unmistakable — the fake clock, not a real sleep.
        _clock.Advance(TimeSpan.FromMilliseconds(50));

        using var second = await client.DeleteAsync($"/v1/shares/{created.Id}", ct);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondJson = await second.JsonAsync(ct);
        secondJson.GetProperty("state").GetString().Should().Be("revoked");

        // The first answer came straight from memory, the second has been through SQLite, which keeps
        // timestamps as unix milliseconds (DS §3.2) — so the comparison is at that resolution.
        secondJson.GetProperty("revokedAt").GetDateTimeOffset()
            .Should().BeCloseTo(revokedAt, TimeSpan.FromMilliseconds(1), "a second revoke keeps the first one's timestamp");

        using var unknown = await client.DeleteAsync("/v1/shares/sh_01J9X4M2K7Q8R3T5V6W7Y8Z9AB", ct);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(unknown, ct)).Code.Should().Be("NotFound");
    }

    /// <summary>FS §10: "<c>path</c> is null for a dangling share". The share still names its node — the id
    /// is how an operator ties the row to the file if it comes back out of the trash — but a dead link does
    /// not keep advertising where that file used to live. The state itself is unchanged: the node is still
    /// on <c>ShareInfo</c>, and this is the DTO deciding not to publish it.</summary>
    [Fact]
    public async Task A_dangling_share_reports_a_null_path_and_still_names_its_node()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = RwClient();
        await UploadAsync(client, "/vol/dangling.bin", ct);
        var created = await CreateAndReadAsync(client, "/vol/dangling.bin", ct);

        using (var listed = await client.GetAsync("/v1/shares", ct))
        {
            var live = ItemOf(await listed.JsonAsync(ct), created.Id);
            live.GetProperty("state").GetString().Should().Be("active");
            live.GetProperty("path").GetString().Should().Be("/vol/dangling.bin");
        }

        // Trashing the file leaves the row pointing at a node the index still holds, so the FK cascade does
        // not fire and `info.Node` is non-null: exactly the case the spec's sentence is about.
        using (await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/dangling.bin"), ct)) { }

        using var after = await client.GetAsync("/v1/shares", ct);
        var item = ItemOf(await after.JsonAsync(ct), created.Id);
        item.GetProperty("state").GetString().Should().Be("dangling");
        item.GetProperty("path").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("nodeId").GetString().Should().NotBeNullOrEmpty();

        // The same shape on the revoke answer, which is the other place ShareJson is written.
        using var revoked = await client.DeleteAsync($"/v1/shares/{created.Id}", ct);
        revoked.StatusCode.Should().Be(HttpStatusCode.OK);
        var revokedJson = await revoked.JsonAsync(ct);

        // Revoked outranks Dangling (DS §8.5), so this row reads "revoked" — and the one state this DTO
        // nulls the path for is Dangling, so the path comes back with it.
        revokedJson.GetProperty("state").GetString().Should().Be("revoked");
        revokedJson.GetProperty("nodeId").GetString().Should().NotBeNullOrEmpty();
        revokedJson.GetProperty("path").GetString().Should().Be("/vol/dangling.bin");
    }

    /// <summary>FS §18: <c>server.publicUrl</c> is required in production precisely because the alternative
    /// is a guess. Unset, the URL is built from the request that asked for it — which is right often enough
    /// to be useful and wrong often enough to warrant the Warning the server logs alongside it.</summary>
    [Fact]
    public async Task Url_falls_back_to_the_request_host_when_publicUrl_is_unset()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await PspsFactory.CreateAsync();
        using var client = factory.CreateClient();
        await UploadAsync(client, "/vol/no-public-url.bin", ct);

        using var response = await CreateShareAsync(client, new { path = "/vol/no-public-url.bin", expiresIn = "P7D" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var url = (await response.JsonAsync(ct)).GetProperty("url").GetString()!;
        url.Should().StartWith("http://localhost/s/");

        // The Warning itself, not just the URL it produced — a fact "never asserted" per the M9 final
        // review, now cheap to close with each factory's own CapturingLogSink.
        factory.Logs.TextSince(0).Should().Contain("server.publicUrl is not set");
    }

    private HttpClient RwClient() => _factory.CreateClient(_rwToken);

    private static JsonElement ItemOf(JsonElement page, string shareId) =>
        page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == shareId);

    private static async Task UploadAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.PutContentAsync(path, TestData.RandomBytes(32), ct: ct);
        response.IsSuccessStatusCode.Should().BeTrue($"the upload of {path} should succeed");
    }

    private static Task<HttpResponseMessage> CreateShareAsync(HttpClient client, object body, CancellationToken ct) =>
        client.PostAsJsonAsync("/v1/shares", body, PspsJsonOptions.Web, ct);

    private static async Task<(string Id, string Url)> CreateAndReadAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await CreateShareAsync(client, new { path, expiresIn = "P7D" }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.JsonAsync(ct);
        return (json.GetProperty("id").GetString()!, json.GetProperty("url").GetString()!);
    }
}
