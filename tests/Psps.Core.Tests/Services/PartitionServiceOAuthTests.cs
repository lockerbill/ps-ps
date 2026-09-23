using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The server-mediated OAuth flow (FS §4.2, DS §7.3, ADR-0020): the server hands out the consent
/// URL, exchanges the authorisation code itself, and only then runs the ordinary add. A grant that does not
/// work never becomes a partition, and the refresh token is at rest encrypted like every other secret config
/// field.</summary>
public sealed class PartitionServiceOAuthTests
{
    private const string Redirect = "http://127.0.0.1:53101/callback/";

    private static readonly ConfigSchema OAuthSchema = new(
    [
        new ConfigField("path", "string", Required: true, Secret: false),
        new ConfigField("refreshToken", "string", Required: true, Secret: true),
        new ConfigField("accountEmail", "string", Required: false, Secret: false),
        new ConfigField("clientId", "string", Required: false, Secret: false),
        new ConfigField("clientSecret", "string", Required: false, Secret: true),
        new ConfigField("tenant", "string", Required: false, Secret: false),
    ]);

    /// <summary>A harness whose only provider is an OAuth one. <paramref name="providerKind"/> picks between
    /// the two client-resolution branches: "fake" has no server-wide settings at all (so the credentials must
    /// come from the request), "gdrive" reads <c>providers.gdrive.*</c>.</summary>
    private static ServiceTestHarness NewHarness(out FakeOAuthFlow flow, string providerKind = "fake")
    {
        flow = new FakeOAuthFlow(providerKind);
        var factory = new FakeAdapterFactory(providerKind) { ConfigSchema = OAuthSchema, OAuth = flow };
        return new ServiceTestHarness(factory);
    }

    private static JsonObject ClientConfig() => new() { ["clientId"] = "cid", ["clientSecret"] = "csecret" };

    private static PartitionCreate Create(string name, string providerKind = "fake") =>
        new(name, providerKind, null, new JsonObject { ["path"] = "/mnt/x" }, null, null);

    [Fact]
    public async Task BeginOAuthAsync_returns_the_providers_url_with_the_state_embedded()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);

        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);

        start.State.Should().HaveLength(43);
        start.AuthorizationUrl.Should().StartWith("https://fake.example/authorize?");
        start.AuthorizationUrl.Should().Contain("state=" + Uri.EscapeDataString(start.State));
        start.AuthorizationUrl.Should().Contain("redirect=" + Uri.EscapeDataString(Redirect));
    }

    [Fact]
    public async Task BeginOAuthAsync_rejects_an_unknown_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);

        var act = () => harness.Partitions.BeginOAuthAsync("nope", Redirect, ClientConfig(), ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("nope");
    }

    [Fact]
    public async Task BeginOAuthAsync_rejects_a_provider_without_an_oauth_flow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();

        var act = () => harness.Partitions.BeginOAuthAsync("fake", Redirect, null, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("has no OAuth flow");
    }

    [Fact]
    public async Task BeginOAuthAsync_rejects_a_redirect_uri_that_is_not_an_absolute_http_url()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);

        var act = () => harness.Partitions.BeginOAuthAsync("fake", "/callback/", ClientConfig(), ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("redirectUri");
    }

    [Fact]
    public async Task BeginOAuthAsync_without_a_client_id_anywhere_names_the_setting_key()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, "gdrive");

        var act = () => harness.Partitions.BeginOAuthAsync("gdrive", Redirect, null, ct);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().Contain("providers.gdrive.clientId");
    }

    [Fact]
    public async Task BeginOAuthAsync_falls_back_to_the_server_wide_provider_client()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var flow, "gdrive");
        harness.Settings.Current.Providers.Gdrive.ClientId = "server-cid";
        harness.Settings.Current.Providers.Gdrive.ClientSecret = "server-csecret";

        await harness.Partitions.BeginOAuthAsync("gdrive", Redirect, null, ct);

        flow.Clients.Should().ContainSingle().Which.ClientId.Should().Be("server-cid");
    }

    /// <summary>The decision (ADR-0022): <see cref="OAuthStart.FlowState"/> is the PKCE verifier, and it is
    /// stripped from what <c>BeginOAuthAsync</c> hands back — the pending flow keeps it, the caller never
    /// sees it.</summary>
    [Fact]
    public async Task BeginOAuthAsync_never_returns_the_flow_state_to_the_caller()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true);
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var start = await harness.Partitions.BeginOAuthAsync("onedrive", Redirect, new JsonObject { ["clientId"] = "cid" }, ct);

        start.FlowState.Should().BeNull();
        flow.FlowState.Should().NotBeNullOrEmpty("the flow itself did mint one — it just never leaves the server");
    }

    /// <summary>A flow whose <see cref="IOAuthFlow.Start"/> mints a PKCE verifier gets that exact value back
    /// in <see cref="IOAuthFlow.ExchangeCodeAsync"/> — proving the value travels through
    /// <see cref="Psps.Core.Services.OAuthStateStore"/> unchanged even though it never reaches the caller.</summary>
    [Fact]
    public async Task AddWithOAuthAsync_passes_the_flow_state_from_start_into_the_exchange()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("fake", publicClient: true);
        var factory = new FakeAdapterFactory("fake") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);
        start.FlowState.Should().BeNull("it must not reach the caller even for a public-client flow");
        var mintedVerifier = flow.FlowState;
        mintedVerifier.Should().NotBeNullOrEmpty();

        await harness.Partitions.AddWithOAuthAsync(Create("acct"), start.State, FakeOAuthFlow.GoodCode, ct);

        flow.ExchangeFlowStates.Should().ContainSingle().Which.Should().Be(mintedVerifier);
    }

    /// <summary>A public-client provider (OneDrive, Dropbox: ADR-0022) starts a flow with only a client id
    /// configured — no secret anywhere — because <see cref="IOAuthFlow.RequiresClientSecret"/> says it needs
    /// none.</summary>
    [Fact]
    public async Task BeginOAuthAsync_with_no_secret_required_starts_with_only_a_client_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true);
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);
        harness.Settings.Current.Providers.Onedrive.ClientId = "server-cid";

        var start = await harness.Partitions.BeginOAuthAsync("onedrive", Redirect, null, ct);

        start.AuthorizationUrl.Should().Contain("code_challenge_method=S256");
        flow.Clients.Should().ContainSingle().Which.ClientSecret.Should().BeNull();
    }

    /// <summary>OneDrive's tenant (ADR-0022 follow-up): a caller-supplied <c>tenant</c> has to reach
    /// <see cref="IOAuthFlow.Start"/> — a single-tenant registration builds its consent URL from it, not the
    /// default <c>common</c> authority — and then land in the finished partition's stored config, the same as
    /// <c>clientId</c> does, so a later reauth (below) and refresh use it too.</summary>
    [Fact]
    public async Task AddWithOAuthAsync_carries_the_tenant_from_the_partial_config_into_the_stored_config()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true);
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var partial = new JsonObject { ["clientId"] = "cid", ["tenant"] = "contoso.onmicrosoft.com" };
        var start = await harness.Partitions.BeginOAuthAsync("onedrive", Redirect, partial, ct);

        flow.Clients.Should().ContainSingle().Which.Tenant.Should().Be("contoso.onmicrosoft.com");

        var partition = await harness.Partitions.AddWithOAuthAsync(Create("acct", "onedrive"), start.State, FakeOAuthFlow.GoodCode, ct);

        var stored = JsonNode.Parse(partition.ConfigJson)!.AsObject();
        stored["tenant"]!.GetValue<string>().Should().Be("contoso.onmicrosoft.com");
    }

    /// <summary>A real flow's <c>Start</c> can refuse a malformed value before any provider request goes out
    /// (OneDrive's bad-tenant check) — and that is the caller's request being wrong, not the provider being
    /// down, so it has to answer 400 like the exchange's own refusal does, not the 502 an unmapped
    /// <see cref="StorageException"/> would become at the HTTP edge.</summary>
    [Fact]
    public async Task BeginOAuthAsync_maps_a_non_auth_start_failure_to_a_validation_exception()
    {
        const string Marker = "CANARY-bad-tenant-value";

        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true)
        {
            StartThrows = () => new StorageException("onedrive", $"the configured tenant is not valid: {Marker}"),
        };
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var act = () => harness.Partitions.BeginOAuthAsync("onedrive", Redirect, new JsonObject { ["clientId"] = "cid" }, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain(Marker);
    }

    /// <summary>A <see cref="StorageAuthException"/> from <c>Start</c> is left alone: <c>Start</c> makes no
    /// provider call, so one from it means the flow itself is misconfigured, which is reported as the
    /// provider failure it is rather than converted to a 400.</summary>
    [Fact]
    public async Task BeginOAuthAsync_leaves_an_auth_failure_from_start_unconverted()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true)
        {
            StartThrows = () => new StorageAuthException("onedrive", "the flow is misconfigured"),
        };
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var act = () => harness.Partitions.BeginOAuthAsync("onedrive", Redirect, new JsonObject { ["clientId"] = "cid" }, ct);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    /// <summary><c>tenant</c> only makes sense for OneDrive, so a caller naming it for a provider whose
    /// schema declares no such field is refused up front, not only after consent when it would have been
    /// merged into the finished config and only then rejected by <c>ConfigSchema.Validate</c> inside
    /// <c>AddWithOAuthAsync</c>.</summary>
    [Fact]
    public async Task BeginOAuthAsync_rejects_a_tenant_for_a_provider_that_does_not_take_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var noTenantSchema = new ConfigSchema(
        [
            new ConfigField("path", "string", Required: true, Secret: false),
            new ConfigField("refreshToken", "string", Required: true, Secret: true),
            new ConfigField("accountEmail", "string", Required: false, Secret: false),
            new ConfigField("clientId", "string", Required: false, Secret: false),
            new ConfigField("clientSecret", "string", Required: false, Secret: true),
        ]);
        var flow = new FakeOAuthFlow("gdrive");
        var factory = new FakeAdapterFactory("gdrive") { ConfigSchema = noTenantSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var act = () => harness.Partitions.BeginOAuthAsync(
            "gdrive", Redirect, new JsonObject { ["clientId"] = "cid", ["tenant"] = "contoso.onmicrosoft.com" }, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("tenant");
    }

    /// <summary>A confidential-client provider (Drive) with a client id configured but no secret anywhere
    /// still throws, naming the setting key — <see cref="IOAuthFlow.RequiresClientSecret"/> defaults to true,
    /// so a missing secret there IS the setup mistake <see cref="OAuthClientResolver"/> exists to catch.</summary>
    [Fact]
    public async Task BeginOAuthAsync_when_a_secret_is_required_and_missing_names_the_setting_key()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, "gdrive");
        harness.Settings.Current.Providers.Gdrive.ClientId = "server-cid";

        var act = () => harness.Partitions.BeginOAuthAsync("gdrive", Redirect, null, ct);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Message.Should().Contain("providers.gdrive.clientSecret");
    }

    [Fact]
    public async Task AddWithOAuthAsync_stores_the_exchanged_refresh_token_encrypted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);

        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);
        var partition = await harness.Partitions.AddWithOAuthAsync(Create("acct"), start.State, FakeOAuthFlow.GoodCode, ct);

        partition.HealthOk.Should().BeTrue("the ordinary add path still runs the health probe");

        var stored = JsonNode.Parse(partition.ConfigJson)!.AsObject();
        stored["refreshToken"]!.GetValue<string>().Should().StartWith("enc:v1:");
        harness.Protector.Unprotect(stored["refreshToken"]!.GetValue<string>()).Should().Be("rt-ok");
        stored["accountEmail"]!.GetValue<string>().Should().Be("user@example.com");

        // The client the flow ran as travels with the partition, so a later token refresh uses it too.
        stored["clientId"]!.GetValue<string>().Should().Be("cid");
        stored["clientSecret"]!.GetValue<string>().Should().StartWith("enc:v1:");

        harness.Partitions.Redact(partition)["refreshToken"]!.GetValue<string>().Should().Be("***");
    }

    [Fact]
    public async Task AddWithOAuthAsync_refuses_an_unknown_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);

        var act = () => harness.Partitions.AddWithOAuthAsync(Create("acct"), "not-a-state", FakeOAuthFlow.GoodCode, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("unknown or expired");
    }

    [Fact]
    public async Task AddWithOAuthAsync_refuses_an_expired_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);

        harness.Clock.Advance(TimeSpan.FromMinutes(11));
        var act = () => harness.Partitions.AddWithOAuthAsync(Create("acct"), start.State, FakeOAuthFlow.GoodCode, ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task AddWithOAuthAsync_refuses_a_reused_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);
        await harness.Partitions.AddWithOAuthAsync(Create("first"), start.State, FakeOAuthFlow.GoodCode, ct);

        var act = () => harness.Partitions.AddWithOAuthAsync(Create("second"), start.State, FakeOAuthFlow.GoodCode, ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task AddWithOAuthAsync_refuses_a_state_started_for_another_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("fake");
        var fake = new FakeAdapterFactory("fake") { ConfigSchema = OAuthSchema, OAuth = flow };
        var other = new FakeAdapterFactory("other") { ConfigSchema = OAuthSchema, OAuth = new FakeOAuthFlow("other") };
        using var harness = new ServiceTestHarness(fake, other);

        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);
        var act = () => harness.Partitions.AddWithOAuthAsync(Create("acct", "other"), start.State, FakeOAuthFlow.GoodCode, ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task AddWithOAuthAsync_creates_no_partition_when_the_exchange_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);

        var act = () => harness.Partitions.AddWithOAuthAsync(Create("acct"), start.State, "bad", ct);

        // A refused code is the request being wrong, not the provider being down, so the adapter's
        // StorageAuthException becomes a ValidationException here rather than at the HTTP edge - and the
        // conversion is confined to the exchange itself, so a LATER auth failure keeps its own type.
        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("authorisation failed");
        harness.Index.Partitions.Should().BeEmpty();
    }

    /// <summary>The conversion to <see cref="ValidationException"/> drops the provider's own exception, which
    /// is the right thing to hand the caller and the wrong thing to leave nowhere: without a log line, a
    /// refused exchange — a redirect URI that does not match the registered one, a consent the user declined,
    /// a client the project disabled — is a bare 400 with nothing anywhere saying which provider refused or
    /// why. The warning is the only record, so it has to exist; and because it sits on the one code path that
    /// has the authorisation code and the client secret in scope, it must carry neither.</summary>
    [Fact]
    public async Task AddWithOAuthAsync_warns_when_the_exchange_is_refused_without_logging_the_code()
    {
        const string BadCode = "CANARY-authorisation-code-4tGv";

        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, "gdrive");
        var start = await harness.Partitions.BeginOAuthAsync("gdrive", Redirect, ClientConfig(), ct);

        var act = () => harness.Partitions.AddWithOAuthAsync(Create("acct", "gdrive"), start.State, BadCode, ct);

        await act.Should().ThrowAsync<ValidationException>();

        var warning = harness.PartitionLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which.Message;
        warning.Should().Contain("gdrive", "the diagnostic is worthless without naming which provider refused");
        warning.Should().NotContain(BadCode);
        warning.Should().NotContain("csecret", "the client secret is in scope on this path and must never reach a sink");
    }

    [Fact]
    public async Task CompleteReauthAsync_warns_when_the_exchange_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var added = await AddViaOAuthAsync(harness, "acct", ct);
        harness.PartitionLog.Entries.Clear();

        var start = await harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);
        var act = () => harness.Partitions.CompleteReauthAsync(added.Id, start.State, "bad", ct);

        await act.Should().ThrowAsync<ValidationException>();

        harness.PartitionLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("fake");
    }

    /// <summary>A partition built on a specific <c>tenant</c> reauthorises against the SAME one —
    /// <see cref="BeginReauthAsync"/> resolves the client from the partition's own stored config (unlike
    /// <c>add</c>, which resolves it from the pending flow's partial config), and that config already
    /// carries whatever <c>tenant</c> the add stored.</summary>
    [Fact]
    public async Task BeginReauthAsync_resolves_the_client_with_the_partitions_stored_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true);
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var partial = new JsonObject { ["clientId"] = "cid", ["tenant"] = "contoso.onmicrosoft.com" };
        var start = await harness.Partitions.BeginOAuthAsync("onedrive", Redirect, partial, ct);
        var added = await harness.Partitions.AddWithOAuthAsync(Create("acct", "onedrive"), start.State, FakeOAuthFlow.GoodCode, ct);
        flow.Clients.Clear();

        await harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);

        flow.Clients.Should().ContainSingle().Which.Tenant.Should().Be("contoso.onmicrosoft.com");
    }

    /// <summary>Dropbox's own config field is <c>appKey</c>, not the generic <c>clientId</c> the OAuth wire
    /// contract (<c>oauth/start</c>'s body, <c>BeginOAuthAsync</c>'s <c>partialConfig</c>) carries it under —
    /// proving both ends of that mapping: the add stores it under <c>appKey</c>, not <c>clientId</c>, and a
    /// later reauth resolves the client from that SAME stored <c>appKey</c> rather than silently falling back
    /// to the server-wide setting or finding nothing.</summary>
    [Fact]
    public async Task AddWithOAuthAsync_and_BeginReauthAsync_use_dropboxs_own_appKey_field_not_the_generic_clientId()
    {
        var ct = TestContext.Current.CancellationToken;
        var dropboxSchema = new ConfigSchema(
        [
            new ConfigField("path", "string", Required: true, Secret: false),
            new ConfigField("refreshToken", "string", Required: true, Secret: true),
            new ConfigField("accountEmail", "string", Required: false, Secret: false),
            new ConfigField("appKey", "string", Required: false, Secret: false),
            new ConfigField("appSecret", "string", Required: false, Secret: true),
        ]);
        var flow = new FakeOAuthFlow("dropbox", publicClient: true);
        var factory = new FakeAdapterFactory("dropbox") { ConfigSchema = dropboxSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var partial = new JsonObject { ["clientId"] = "partition-app-key" };
        var start = await harness.Partitions.BeginOAuthAsync("dropbox", Redirect, partial, ct);
        var added = await harness.Partitions.AddWithOAuthAsync(Create("acct", "dropbox"), start.State, FakeOAuthFlow.GoodCode, ct);

        var stored = JsonNode.Parse(added.ConfigJson)!.AsObject();
        stored["appKey"]!.GetValue<string>().Should().Be("partition-app-key");
        stored.ContainsKey("clientId").Should().BeFalse("the wire field name must not leak into the stored config");

        flow.Clients.Clear();
        await harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);

        flow.Clients.Should().ContainSingle().Which.ClientId.Should().Be("partition-app-key");
    }

    /// <summary>The same <c>Start</c> mapping as <c>BeginOAuthAsync</c>'s, on the reauth half: a non-auth
    /// <see cref="StorageException"/> from <c>Start</c> — reading a malformed value out of the partition's own
    /// stored config this time, rather than a caller-supplied one — is a 400, not the 502 an unmapped
    /// provider failure would become.</summary>
    [Fact]
    public async Task BeginReauthAsync_maps_a_non_auth_start_failure_to_a_validation_exception()
    {
        const string Marker = "CANARY-bad-tenant-value";

        var ct = TestContext.Current.CancellationToken;
        var flow = new FakeOAuthFlow("onedrive", publicClient: true);
        var factory = new FakeAdapterFactory("onedrive") { ConfigSchema = OAuthSchema, OAuth = flow };
        using var harness = new ServiceTestHarness(factory);

        var start = await harness.Partitions.BeginOAuthAsync("onedrive", Redirect, new JsonObject { ["clientId"] = "cid" }, ct);
        var added = await harness.Partitions.AddWithOAuthAsync(Create("acct", "onedrive"), start.State, FakeOAuthFlow.GoodCode, ct);

        flow.StartThrows = () => new StorageException("onedrive", $"the configured tenant is not valid: {Marker}");

        var act = () => harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain(Marker);
    }

    [Fact]
    public async Task BeginReauthAsync_refuses_a_partition_whose_provider_has_no_oauth_flow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("plain");

        var act = () => harness.Partitions.BeginReauthAsync(partition.Id, Redirect, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("has no OAuth flow");
    }

    [Fact]
    public async Task CompleteReauthAsync_replaces_the_token_and_restores_the_previous_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var flow);
        var added = await AddViaOAuthAsync(harness, "acct", ct);

        // What a revoked grant leaves behind: the breaker has moved the partition to unreachable with
        // auth_failure set, remembering the state to come back to (FS §4.3).
        await ((Psps.Core.Abstractions.Index.IPartitionRepository)harness.Index)
            .RecordHealthAsync(added.Id, ok: false, "auth", harness.Clock.UtcNow, false, authFailure: true, ct);
        await ((Psps.Core.Abstractions.Index.IPartitionRepository)harness.Index)
            .SetStateAsync(added.Id, PartitionState.Unreachable, "readonly", ct);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var before = harness.Index.Partitions[added.Id].UpdatedAt;

        var start = await harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);
        var reauthorised = await harness.Partitions.CompleteReauthAsync(added.Id, start.State, FakeOAuthFlow.GoodCode, ct);

        flow.ExchangeCalls.Should().Be(2, "once for the add, once for the reauth");
        var stored = JsonNode.Parse(harness.Index.Partitions[added.Id].ConfigJson)!.AsObject();
        harness.Protector.Unprotect(stored["refreshToken"]!.GetValue<string>()).Should().Be("rt-ok");
        stored["path"]!.GetValue<string>().Should().Be("/mnt/x", "the rest of the config is left alone");

        harness.Index.Partitions[added.Id].UpdatedAt.Should().BeAfter(before, "the adapter registry re-keys on updated_at");
        reauthorised.State.Should().Be(PartitionState.ReadOnly);
        reauthorised.HealthOk.Should().BeTrue();
        reauthorised.AuthFailure.Should().BeFalse();
    }

    [Fact]
    public async Task CompleteReauthAsync_refuses_a_state_issued_for_another_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var one = await AddViaOAuthAsync(harness, "one", ct);
        var two = await AddViaOAuthAsync(harness, "two", ct);

        var start = await harness.Partitions.BeginReauthAsync(one.Id, Redirect, ct);
        var act = () => harness.Partitions.CompleteReauthAsync(two.Id, start.State, FakeOAuthFlow.GoodCode, ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("does not belong");
    }

    [Fact]
    public async Task CompleteReauthAsync_leaves_the_stored_token_alone_when_the_exchange_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var added = await AddViaOAuthAsync(harness, "acct", ct);
        var before = harness.Index.Partitions[added.Id].ConfigJson;

        var start = await harness.Partitions.BeginReauthAsync(added.Id, Redirect, ct);
        var act = () => harness.Partitions.CompleteReauthAsync(added.Id, start.State, "bad", ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("authorisation failed");
        harness.Index.Partitions[added.Id].ConfigJson.Should().Be(before);
    }

    private static async Task<Partition> AddViaOAuthAsync(ServiceTestHarness harness, string name, CancellationToken ct)
    {
        var start = await harness.Partitions.BeginOAuthAsync("fake", Redirect, ClientConfig(), ct);
        return await harness.Partitions.AddWithOAuthAsync(Create(name), start.State, FakeOAuthFlow.GoodCode, ct);
    }
}
