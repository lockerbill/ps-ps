using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>/v1/auth/s3</c> (FS §12.2): admin-only, the secret access key is returned once at creation and
/// never again, and <c>admin</c> is not an S3 scope.</summary>
public sealed class AuthS3EndpointsTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Post_creates_a_credential_and_returns_the_secret_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();

        using var response = await admin.PostAsJsonAsync("/v1/auth/s3", new { name = "rclone", scope = "rw" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        json.GetProperty("id").GetString().Should().StartWith("sc_");
        json.GetProperty("name").GetString().Should().Be("rclone");
        json.GetProperty("scope").GetString().Should().Be("rw");
        Regex.IsMatch(json.GetProperty("accessKeyId").GetString()!, "^PSPS[A-Z0-9]{16}$").Should().BeTrue();
        json.GetProperty("secretAccessKey").GetString().Should().HaveLength(40);
        json.GetProperty("createdAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Get_lists_credentials_without_any_secret()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro, "list-me");

        using var response = await admin.GetAsync("/v1/auth/s3", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var raw = await response.Content.ReadAsStringAsync(ct);
        raw.Should().NotContain(secret);
        raw.Should().NotContainEquivalentOf("secret", "no property of a list entry mentions a secret");

        var entry = JsonDocument.Parse(raw).RootElement.EnumerateArray()
            .First(c => c.GetProperty("name").GetString() == "list-me");
        entry.GetProperty("accessKeyId").GetString().Should().Be(accessKeyId);
        entry.GetProperty("scope").GetString().Should().Be("ro");
        entry.TryGetProperty("secretAccessKey", out _).Should().BeFalse();
        entry.GetProperty("revokedAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Delete_revokes_the_credential()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();

        using var created = await admin.PostAsJsonAsync("/v1/auth/s3", new { name = "revoke-me", scope = "rw" }, ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;

        using var deleted = await admin.DeleteAsync($"/v1/auth/s3/{id}", ct);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var list = await admin.GetAsync("/v1/auth/s3", ct);
        var entry = (await list.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray()
            .First(c => c.GetProperty("id").GetString() == id);
        entry.GetProperty("revokedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Delete_of_an_unknown_id_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();

        using var response = await admin.DeleteAsync("/v1/auth/s3/sc_missing", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("NotFound");
    }

    [Fact]
    public async Task Post_with_the_admin_scope_returns_400_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();

        using var response = await admin.PostAsJsonAsync("/v1/auth/s3", new { name = "root", scope = "admin" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Rw_key_is_forbidden_on_every_verb()
    {
        var ct = TestContext.Current.CancellationToken;
        var rwToken = await _factory.CreateKeyAsync(ApiScope.Rw);
        using var rw = _factory.CreateClient(rwToken);

        using var post = await rw.PostAsJsonAsync("/v1/auth/s3", new { name = "nope", scope = "ro" }, ct);
        post.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var get = await rw.GetAsync("/v1/auth/s3", ct);
        get.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var delete = await rw.DeleteAsync("/v1/auth/s3/sc_whatever", ct);
        delete.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
