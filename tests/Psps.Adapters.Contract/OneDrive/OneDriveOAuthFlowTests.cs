using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>OneDrive's server half of the authorisation-code flow (DS §7.3, ADR-0020, ADR-0022): a PUBLIC
/// client, so the consent URL carries a PKCE challenge instead of a secret and the verifier travels as
/// <see cref="OAuthStart.FlowState"/> to be spent at <see cref="OneDriveOAuthFlow.ExchangeCodeAsync"/>.
///
/// <para>The authorisation code, the client secret and the tokens are all canaries here: none of them may
/// appear in a message or an exception, whatever the provider answers.</para></summary>
public sealed class OneDriveOAuthFlowTests
{
    private const string RedirectUri = "http://127.0.0.1:53312/";
    private const string State = "st_01JQZ8V9";
    private const string Code = "CANARY-authorisation-code-M.R3_ab";

    private static readonly OAuthClientCredentials PublicClient = new(OneDriveTestClient.ClientId, null);
    private static readonly OAuthClientCredentials ConfidentialClient = new(OneDriveTestClient.ClientId, OneDriveTestClient.ClientSecret);

    [Fact]
    public void The_provider_kind_matches_the_factory()
    {
        new OneDriveOAuthFlow().ProviderKind.Should().Be("onedrive");
    }

    /// <summary>Unlike Drive's, OneDrive's registered application is a public client (ADR-0022): it
    /// authenticates the code exchange with PKCE instead of a secret.</summary>
    [Fact]
    public void The_flow_does_not_require_a_client_secret()
    {
        new OneDriveOAuthFlow().RequiresClientSecret.Should().BeFalse();
    }

    [Fact]
    public void Start_builds_a_consent_url_carrying_the_tenant_scopes_pkce_and_state()
    {
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);

        start.State.Should().Be(State);
        start.FlowState.Should().NotBeNullOrEmpty();

        var url = new Uri(start.AuthorizationUrl);
        url.Host.Should().Be("login.microsoftonline.com");
        url.AbsolutePath.Should().Be("/common/oauth2/v2.0/authorize");

        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        query["client_id"].Should().Be(OneDriveTestClient.ClientId);
        query["redirect_uri"].Should().Be(RedirectUri);
        query["state"].Should().Be(State);
        query["response_type"].Should().Be("code");
        query["scope"].Should().Be("Files.ReadWrite.All offline_access User.Read");
        query["code_challenge_method"].Should().Be("S256");
        query["code_challenge"].Should().Be(PkceChallenge.Challenge(start.FlowState!));
    }

    [Fact]
    public void Start_never_puts_a_configured_client_secret_in_the_url()
    {
        var start = new OneDriveOAuthFlow().Start(ConfidentialClient, RedirectUri, State);

        start.AuthorizationUrl.Should().NotContain(OneDriveTestClient.ClientSecret);
    }

    [Fact]
    public async Task ExchangeCodeAsync_posts_the_verifier_and_no_secret_when_none_was_configured()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(OneDriveTestClient.RefreshToken)));
        handler.Always(IsMe, _ => Scripted.Json("{\"mail\":\"someone@example.com\"}"));

        var result = await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.RefreshToken.Should().Be(OneDriveTestClient.RefreshToken);
        result.AccountEmail.Should().Be("someone@example.com");

        var token = handler.RequestsMatching(r => r.Uri.Host == "login.microsoftonline.com").Should().ContainSingle().Which;
        token.BodyText.Should().Contain("grant_type=authorization_code");
        token.BodyText.Should().Contain(Uri.EscapeDataString(Code));
        token.BodyText.Should().Contain("code_verifier=" + Uri.EscapeDataString(start.FlowState!));
        token.BodyText.Should().Contain("client_id=" + Uri.EscapeDataString(OneDriveTestClient.ClientId));
        token.BodyText.Should().NotContain("client_secret");
    }

    [Fact]
    public async Task ExchangeCodeAsync_includes_the_client_secret_when_one_was_configured()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(ConfidentialClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(OneDriveTestClient.RefreshToken)));
        handler.Always(IsMe, _ => Scripted.Json("{\"mail\":\"someone@example.com\"}"));

        await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(ConfidentialClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var token = handler.RequestsMatching(r => r.Uri.Host == "login.microsoftonline.com").Should().ContainSingle().Which;
        token.BodyText.Should().Contain("client_secret=" + Uri.EscapeDataString(OneDriveTestClient.ClientSecret));
    }

    /// <summary>The account email is a nicety — it is only shown in partition listings. A OneDrive that will
    /// not say who it belongs to must not cost the user the grant they just gave.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_still_succeeds_when_the_account_cannot_be_named()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(OneDriveTestClient.RefreshToken)));
        handler.Always(IsMe, _ => Scripted.Error(HttpStatusCode.Forbidden));

        var result = await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.RefreshToken.Should().Be(OneDriveTestClient.RefreshToken);
        result.AccountEmail.Should().BeNull();
    }

    /// <summary><c>userPrincipalName</c> is the fallback for an account with no <c>mail</c> — a personal
    /// Microsoft account signed in with a phone number, for instance.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_falls_back_to_userPrincipalName_when_mail_is_absent()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(OneDriveTestClient.RefreshToken)));
        handler.Always(IsMe, _ => Scripted.Json("{\"userPrincipalName\":\"someone@outlook.com\"}"));

        var result = await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.AccountEmail.Should().Be("someone@outlook.com");
    }

    [Fact]
    public async Task ExchangeCodeAsync_reports_a_refused_code_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(
            IsToken,
            _ => Scripted.Json("{\"error\":\"invalid_grant\",\"error_description\":\"AADSTS70000: malformed code.\"}", HttpStatusCode.BadRequest));

        var act = async () => await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Provider.Should().Be("onedrive");
        thrown.Message.Should().Contain("invalid_grant");
        AssertNoSecret(thrown, start.FlowState!);
    }

    /// <summary>A grant with no refresh token would produce a partition that works until the access token
    /// expires an hour later, so the flow refuses it and says what to do.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_refuses_a_grant_that_carries_no_refresh_token()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json("{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600}"));

        var act = async () => await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain("refresh token");
        AssertNoSecret(thrown, start.FlowState!);
    }

    [Fact]
    public async Task ExchangeCodeAsync_reports_a_token_endpoint_that_is_down_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        var start = new OneDriveOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Throw(IsToken, () => new HttpRequestException("no route to host"), times: int.MaxValue);

        var act = async () => await new OneDriveOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    private static string TokenJson(string refreshToken) =>
        $"{{\"access_token\":{Scripted.Quote(OneDriveTestClient.AccessToken)},\"token_type\":\"Bearer\"," +
        $"\"expires_in\":3600,\"refresh_token\":{Scripted.Quote(refreshToken)}}}";

    private static bool IsToken(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && (request.RequestUri?.Host.Contains("login.microsoftonline.com", StringComparison.Ordinal) ?? false);

    private static bool IsMe(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get
        && request.RequestUri is { } uri
        && uri.Host == "graph.microsoft.com"
        && uri.AbsolutePath.Contains("/me", StringComparison.Ordinal);

    private static void AssertNoSecret(Exception thrown, string verifier)
    {
        var text = thrown.ToString();
        text.Should().NotContain(Code);
        text.Should().NotContain(verifier);
        text.Should().NotContain(OneDriveTestClient.RefreshToken);
        text.Should().NotContain(OneDriveTestClient.AccessToken);
    }
}
