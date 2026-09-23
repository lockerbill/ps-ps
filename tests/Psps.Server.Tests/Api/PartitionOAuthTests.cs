using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>The server-mediated OAuth routes of FS §13 — <c>POST /v1/partitions/oauth/start</c>, the
/// <c>oauth</c> block on <c>POST /v1/partitions</c>, and <c>POST /v1/partitions/{id}/reauth[/complete]</c>
/// (DS §7.3, ADR-0020). A <see cref="FakeOAuthAdapterFactory"/> registered as provider <c>fake</c> stands in
/// for Drive, so the whole flow is exercised without a browser or a Google project.
///
/// <para>The fake resolves no server-wide client (only <c>gdrive</c>/<c>onedrive</c>/<c>dropbox</c> have
/// settings), so every start here passes its own <c>clientId</c>/<c>clientSecret</c> — which is also the
/// partition-config-first branch of the client resolver.</para></summary>
public sealed class PartitionOAuthTests : IAsyncLifetime
{
    private const string Provider = "fake";
    private const string PublicProvider = "fake-public";
    private const string RedirectUri = "http://127.0.0.1:1234/callback/";

    private PspsFactory _factory = null!;
    private FakeOAuthAdapterFactory _publicFactory = null!;

    public async ValueTask InitializeAsync()
    {
        _publicFactory = new FakeOAuthAdapterFactory(PublicProvider, publicClient: true);
        _factory = await PspsFactory.CreateAsync(options =>
            options.ConfigureServices = services =>
            {
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory());
                services.ReplaceAdapterFactory(_publicFactory);

                // Dropbox's own schema (FakeOAuthAdapterFactory.BuildSchema) is the only kind here that
                // genuinely declares no tenant field, unlike the neutral "fake"/"fake-public" ones — which
                // is what Oauth_start_with_a_tenant_for_a_provider_that_does_not_take_one_is_400_validation
                // needs.
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory("dropbox", publicClient: true));
            });
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Oauth_start_returns_the_provider_url_carrying_the_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var (state, authorizationUrl) = await StartAsync(client, ct);

        state.Should().NotBeNullOrEmpty();
        authorizationUrl.Should().StartWith("https://fake.example/authorize?");
        authorizationUrl.Should().Contain(Uri.EscapeDataString(state));
        authorizationUrl.Should().Contain(Uri.EscapeDataString(RedirectUri));
    }

    [Fact]
    public async Task Oauth_start_needs_an_admin_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var rwKey = await _factory.CreateKeyAsync(ApiScope.Rw);
        using var client = _factory.CreateClient(rwKey);

        using var response = await client.PostAsJsonAsync("/v1/partitions/oauth/start", StartBody(), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>ADR-0022: a public-client provider's PKCE verifier is generated on the server and never put
    /// on the wire. The JSON body is asserted on raw, not through a typed DTO, so a field added to
    /// <c>OAuthStartJson</c> later would fail this test rather than silently pass it.</summary>
    [Fact]
    public async Task Oauth_start_for_a_public_client_provider_leaks_no_verifier_and_asks_for_pkce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions/oauth/start",
            new { provider = PublicProvider, redirectUri = RedirectUri, clientId = "test-client" },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var raw = await response.Content.ReadAsStringAsync(ct);

        using var document = JsonDocument.Parse(raw);
        document.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["state", "authorizationUrl"]);

        var verifier = _publicFactory.Flow.LastVerifier;
        verifier.Should().NotBeNullOrEmpty("the flow did mint one — it just must never reach the wire");
        raw.Should().NotContain(verifier!);

        document.RootElement.GetProperty("authorizationUrl").GetString().Should().Contain("code_challenge_method=S256");
    }

    [Fact]
    public async Task Oauth_start_for_a_provider_with_no_flow_is_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions/oauth/start",
            new { provider = "localfs", redirectUri = RedirectUri },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("no OAuth flow");
    }

    /// <summary>A caller naming <c>tenant</c> for a provider whose schema declares none is refused up front,
    /// at <c>oauth/start</c> — before the caller ever completes consent — not only later when the merged
    /// config fails <c>ConfigSchema.Validate</c> at create.</summary>
    [Fact]
    public async Task Oauth_start_with_a_tenant_for_a_provider_that_does_not_take_one_is_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions/oauth/start",
            new { provider = "dropbox", redirectUri = RedirectUri, clientId = "test-app-key", tenant = "contoso.onmicrosoft.com" },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("tenant");
    }

    [Fact]
    public async Task Post_partition_with_an_oauth_block_creates_it_with_a_redacted_refresh_token()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var (state, _) = await StartAsync(client, ct);

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "acct", provider = Provider, oauth = new { state, code = FakeOAuthFlow.GoodCode } },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        var json = await response.JsonAsync(ct);
        json.GetProperty("provider").GetString().Should().Be(Provider);

        var config = json.GetProperty("config");
        config.GetProperty("refreshToken").GetString().Should().Be("***");
        config.GetProperty("accountEmail").GetString().Should().Be(FakeOAuthFlow.AccountEmail);
        config.GetProperty("clientSecret").GetString().Should().Be("***");
    }

    [Fact]
    public async Task Post_partition_with_an_unknown_oauth_state_is_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "never", provider = Provider, oauth = new { state = "not-a-state", code = FakeOAuthFlow.GoodCode } },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("oauth state unknown or expired");
    }

    [Fact]
    public async Task Post_partition_whose_code_the_provider_refuses_is_400_and_creates_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var (state, _) = await StartAsync(client, ct);

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "refused", provider = Provider, oauth = new { state, code = "bad" } },
            ct);

        // An OAuth exchange the provider refuses is the caller's problem (a declined consent, a reused code),
        // not a provider outage — so 400 Validation rather than the 502 a bare StorageAuthException maps to.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("authorisation failed");

        using var list = await client.GetAsync("/v1/partitions", ct);
        var partitions = await list.JsonAsync(ct);
        partitions.EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().NotContain("refused");
    }

    [Fact]
    public async Task An_auth_failure_after_the_exchange_stays_a_provider_error()
    {
        var ct = TestContext.Current.CancellationToken;
        const string name = "scope-denied";

        // The code exchange succeeds; the health probe that follows it is refused — an app the account's
        // admin revoked, or a grant missing a scope. Re-running the flow cannot fix that, so calling it
        // "authorisation failed: the provider refused the authorisation code" would be a lie that sends the
        // admin round the same loop, and it would demote a real provider failure to a client error.
        FaultyAdapterControl.For(name).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpHealth ? new StorageAuthException(Provider, "the grant is missing a scope") : null;

        try
        {
            using var client = _factory.CreateClient();
            var (state, _) = await StartAsync(client, ct);

            using var response = await client.PostAsJsonAsync(
                "/v1/partitions",
                new { name, provider = Provider, oauth = new { state, code = FakeOAuthFlow.GoodCode } },
                ct);

            response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
            var envelope = await Envelope.ReadAsync(response, ct);
            envelope.Code.Should().Be("ProviderError");
            envelope.Message.Should().NotContain("authorisation failed");
        }
        finally
        {
            FaultyAdapterControl.Reset(name);
        }
    }

    [Fact]
    public async Task Reauth_replaces_the_refresh_token_and_moves_updated_at()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var added = await AddPartitionAsync(client, "reauth-me", ct);
        var id = added.GetProperty("id").GetString()!;
        var addedAt = added.GetProperty("updatedAt").GetDateTimeOffset();

        using var begun = await client.PostAsJsonAsync($"/v1/partitions/{id}/reauth", new { redirectUri = RedirectUri }, ct);
        begun.StatusCode.Should().Be(HttpStatusCode.OK, await begun.Content.ReadAsStringAsync(ct));
        var start = await begun.JsonAsync(ct);
        var state = start.GetProperty("state").GetString()!;
        start.GetProperty("authorizationUrl").GetString().Should().Contain(Uri.EscapeDataString(state));

        using var completed = await client.PostAsJsonAsync(
            $"/v1/partitions/{id}/reauth/complete",
            new { state, code = FakeOAuthFlow.GoodCode },
            ct);

        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync(ct));
        var partition = await completed.JsonAsync(ct);
        partition.GetProperty("id").GetString().Should().Be(id);
        partition.GetProperty("config").GetProperty("refreshToken").GetString().Should().Be("***");
        partition.GetProperty("updatedAt").GetDateTimeOffset().Should().BeOnOrAfter(addedAt);
        partition.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Reauth_complete_with_a_state_from_another_flow_is_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var added = await AddPartitionAsync(client, "reauth-wrong-state", ct);
        var id = added.GetProperty("id").GetString()!;

        // A state minted by an ADD flow, offered to a reauth: it belongs to no partition.
        var (state, _) = await StartAsync(client, ct);

        using var response = await client.PostAsJsonAsync(
            $"/v1/partitions/{id}/reauth/complete",
            new { state, code = FakeOAuthFlow.GoodCode },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Reauth_on_a_partition_whose_provider_has_no_oauth_flow_is_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/partitions/local-1/reauth", new { redirectUri = RedirectUri }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("no OAuth flow");
    }

    private static object StartBody() =>
        new { provider = Provider, redirectUri = RedirectUri, clientId = "test-client", clientSecret = "test-secret" };

    private static async Task<(string State, string AuthorizationUrl)> StartAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/v1/partitions/oauth/start", StartBody(), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));

        var json = await response.JsonAsync(ct);
        return (json.GetProperty("state").GetString()!, json.GetProperty("authorizationUrl").GetString()!);
    }

    private static async Task<JsonElement> AddPartitionAsync(HttpClient client, string name, CancellationToken ct)
    {
        var (state, _) = await StartAsync(client, ct);

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name, provider = Provider, oauth = new { state, code = FakeOAuthFlow.GoodCode } },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return await response.JsonAsync(ct);
    }
}
