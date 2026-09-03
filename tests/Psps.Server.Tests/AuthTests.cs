using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>API-key authentication and scope authorization (task-6-brief.md "Auth"; FS §12.1, contracts.md
/// "Auth").</summary>
public sealed class AuthTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task No_auth_header_returns_401()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient(token: "");

        using var response = await client.GetAsync(HttpExtensions.ListUri("/"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Unauthorized");
    }

    [Fact]
    public async Task Garbage_bearer_token_returns_401()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient("garbage-not-a-real-token");

        using var response = await client.GetAsync(HttpExtensions.ListUri("/"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Ro_key_put_returns_403_forbidden()
    {
        var ct = TestContext.Current.CancellationToken;
        var roToken = await _factory.CreateKeyAsync(ApiScope.Ro);
        using var client = _factory.CreateClient(roToken);

        using var response = await client.PutContentAsync("/vol/ro-blocked.bin", TestData.RandomBytes(8), ct: ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Forbidden");
    }

    [Fact]
    public async Task Ro_key_get_returns_200()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (await admin.PutContentAsync("/vol/ro-readable.bin", TestData.RandomBytes(8), ct: ct)) { }

        var roToken = await _factory.CreateKeyAsync(ApiScope.Ro);
        using var roClient = _factory.CreateClient(roToken);
        using var response = await roClient.GetAsync(HttpExtensions.ContentUri("/vol/ro-readable.bin"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Revoked_key_returns_401_immediately()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var keyName = "revoke-me-" + Guid.NewGuid().ToString("N");
        var token = await _factory.CreateKeyAsync(ApiScope.Ro, keyName);

        using var listResponse = await admin.GetAsync("/v1/auth/keys", ct);
        var keys = await listResponse.JsonAsync(ct);
        var keyId = keys.EnumerateArray().First(k => k.GetProperty("name").GetString() == keyName).GetProperty("id").GetString();

        using var revokeResponse = await admin.DeleteAsync($"/v1/auth/keys/{keyId}", ct);
        revokeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var revokedClient = _factory.CreateClient(token);
        using var response = await revokedClient.GetAsync(HttpExtensions.ListUri("/"), ct);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Post_auth_keys_with_rw_key_returns_403()
    {
        var ct = TestContext.Current.CancellationToken;
        var rwToken = await _factory.CreateKeyAsync(ApiScope.Rw);
        using var rwClient = _factory.CreateClient(rwToken);

        using var response = await rwClient
            .PostAsJsonAsync("/v1/auth/keys", new { name = "nope", scope = "ro" }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Get_auth_keys_lists_prefix_only_never_token()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var token = await _factory.CreateKeyAsync(ApiScope.Ro, "prefix-test");

        using var response = await admin.GetAsync("/v1/auth/keys", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var raw = await response.Content.ReadAsStringAsync(ct);
        raw.Should().NotContain(token);

        var keys = JsonDocument.Parse(raw).RootElement;
        var entry = keys.EnumerateArray().First(k => k.GetProperty("name").GetString() == "prefix-test");
        entry.TryGetProperty("token", out _).Should().BeFalse();
        entry.GetProperty("prefix").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Health_ready_openapi_work_without_auth()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient(token: "");

        using var health = await client.GetAsync("/healthz", ct);
        health.StatusCode.Should().Be(HttpStatusCode.OK);

        using var ready = await client.GetAsync("/readyz", ct);
        ready.StatusCode.Should().Be(HttpStatusCode.OK);

        using var openapi = await client.GetAsync("/openapi/v1.json", ct);
        openapi.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
