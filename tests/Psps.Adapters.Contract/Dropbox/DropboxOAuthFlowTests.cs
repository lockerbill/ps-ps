using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Dropbox's server half of the authorisation-code flow (DS §7.5, ADR-0020, ADR-0022): a PUBLIC
/// client, so the consent URL carries a PKCE challenge instead of a secret and the verifier travels as
/// <see cref="OAuthStart.FlowState"/> to be spent at <see cref="DropboxOAuthFlow.ExchangeCodeAsync"/>.
///
/// <para>The authorisation code, the app secret and the tokens are all canaries here: none of them may appear
/// in a message or an exception, whatever the provider answers.</para></summary>
public sealed class DropboxOAuthFlowTests
{
    private const string RedirectUri = "http://127.0.0.1:53312/";
    private const string State = "st_01JQZ8V9";
    private const string Code = "CANARY-authorisation-code-M.R3_ab";

    private static readonly OAuthClientCredentials PublicClient = new(DropboxTestClient.AppKey, null);
    private static readonly OAuthClientCredentials ConfidentialClient = new(DropboxTestClient.AppKey, DropboxTestClient.AppSecret);

    [Fact]
    public void The_provider_kind_matches_the_factory()
    {
        new DropboxOAuthFlow().ProviderKind.Should().Be("dropbox");
    }

    /// <summary>Dropbox's registered application is a public client (ADR-0022): it authenticates the code
    /// exchange with PKCE instead of a secret.</summary>
    [Fact]
    public void The_flow_does_not_require_an_app_secret()
    {
        new DropboxOAuthFlow().RequiresClientSecret.Should().BeFalse();
    }

    [Fact]
    public void Start_builds_the_authorize_url_with_pkce_and_offline_access()
    {
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);

        start.State.Should().Be(State);
        start.FlowState.Should().NotBeNullOrEmpty();

        var url = new Uri(start.AuthorizationUrl);
        url.Host.Should().Be("www.dropbox.com");
        url.AbsolutePath.Should().Be("/oauth2/authorize");

        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        query["client_id"].Should().Be(DropboxTestClient.AppKey);
        query["redirect_uri"].Should().Be(RedirectUri);
        query["state"].Should().Be(State);
        query["response_type"].Should().Be("code");
        query["token_access_type"].Should().Be("offline");
        query["code_challenge_method"].Should().Be("S256");
        query["code_challenge"].Should().Be(PkceChallenge.Challenge(start.FlowState!));
    }

    [Fact]
    public void Start_never_puts_a_configured_app_secret_in_the_url()
    {
        var start = new DropboxOAuthFlow().Start(ConfidentialClient, RedirectUri, State);

        start.AuthorizationUrl.Should().NotContain(DropboxTestClient.AppSecret);
    }

    [Fact]
    public async Task ExchangeCodeAsync_posts_the_verifier_and_no_secret_when_none_was_configured()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(DropboxTestClient.RefreshToken)));
        handler.Always(IsAccount, _ => Scripted.Json("{\"email\":\"someone@example.com\"}"));

        var result = await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.RefreshToken.Should().Be(DropboxTestClient.RefreshToken);
        result.AccountEmail.Should().Be("someone@example.com");

        var token = handler.RequestsMatching(r => r.Uri.Host == "api.dropboxapi.com" && r.Uri.AbsolutePath == "/oauth2/token").Should().ContainSingle().Which;
        token.BodyText.Should().Contain("grant_type=authorization_code");
        token.BodyText.Should().Contain(Uri.EscapeDataString(Code));
        token.BodyText.Should().Contain("code_verifier=" + Uri.EscapeDataString(start.FlowState!));
        token.BodyText.Should().Contain("client_id=" + Uri.EscapeDataString(DropboxTestClient.AppKey));
        token.BodyText.Should().NotContain("client_secret");
    }

    [Fact]
    public async Task ExchangeCodeAsync_includes_the_app_secret_when_one_was_configured()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(ConfidentialClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(DropboxTestClient.RefreshToken)));
        handler.Always(IsAccount, _ => Scripted.Json("{\"email\":\"someone@example.com\"}"));

        await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(ConfidentialClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var token = handler.RequestsMatching(r => r.Uri.Host == "api.dropboxapi.com" && r.Uri.AbsolutePath == "/oauth2/token").Should().ContainSingle().Which;
        token.BodyText.Should().Contain("client_secret=" + Uri.EscapeDataString(DropboxTestClient.AppSecret));
    }

    /// <summary>The account email is a nicety — it is only shown in partition listings. A Dropbox that will
    /// not say who it belongs to must not cost the user the grant they just gave.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_still_succeeds_when_the_account_cannot_be_named()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(DropboxTestClient.RefreshToken)));
        handler.Always(IsAccount, _ => Scripted.Error(HttpStatusCode.Forbidden));

        var result = await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.RefreshToken.Should().Be(DropboxTestClient.RefreshToken);
        result.AccountEmail.Should().BeNull();
    }

    /// <summary><see cref="HttpClient"/> reports its OWN request timeout as a
    /// <see cref="TaskCanceledException"/> — an <see cref="OperationCanceledException"/> subtype — which is
    /// NOT the caller's own <c>ct</c> firing (that one is <see cref="CancellationToken.None"/> here and never
    /// requests cancellation). An account-info timeout must still answer null rather than let that exception
    /// escape and fail the whole exchange over a nicety.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_still_succeeds_when_an_account_request_times_out()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json(TokenJson(DropboxTestClient.RefreshToken)));
        handler.Throw(IsAccount, () => new TaskCanceledException("the request timed out"), times: 1);

        var result = await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        result.RefreshToken.Should().Be(DropboxTestClient.RefreshToken);
        result.AccountEmail.Should().BeNull();
    }

    /// <summary>The same timeout on the TOKEN endpoint is not a nicety — it has to map to an auth failure
    /// like every other transport failure the exchange can hit, not escape raw.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_maps_a_token_endpoint_timeout_to_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Throw(IsToken, () => new TaskCanceledException("the request timed out"), times: 1);

        var act = async () => await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    /// <summary>A refused code is reported as an auth failure that names neither the code, the verifier nor
    /// any token — the message says which Dropbox error it was and nothing more. <c>invalid_grant</c> is
    /// Dropbox's own word for "this refresh token/code is revoked or expired" — only re-consent cures it, so
    /// it is marked permanent the same way a revoked refresh token is (<see cref="DropboxErrors.PermanentAuthKey"/>),
    /// which is what tells <c>partition reauth</c> apart from "try again later".</summary>
    [Fact]
    public async Task ExchangeCodeAsync_reports_a_refused_code_as_an_auth_failure_naming_neither_code_nor_token()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(
            IsToken,
            _ => Scripted.Json("{\"error\":\"invalid_grant\",\"error_description\":\"authorization code has expired.\"}", HttpStatusCode.BadRequest));

        var act = async () => await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Provider.Should().Be("dropbox");
        thrown.Message.Should().Contain("invalid_grant");
        thrown.Data[DropboxErrors.PermanentAuthKey].Should().Be(true);
        AssertNoSecret(thrown, start.FlowState!);
    }

    /// <summary>The same refusal, but through a CONFIDENTIAL client: the app secret sent alongside the PKCE
    /// verifier must never surface in the exception either — <see cref="AssertNoSecret"/> checks it alongside
    /// the code, the verifier and the tokens.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_never_puts_a_confidential_clients_secret_in_the_exception()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(ConfidentialClient, RedirectUri, State);
        handler.Always(
            IsToken,
            _ => Scripted.Json("{\"error\":\"invalid_grant\",\"error_description\":\"authorization code has expired.\"}", HttpStatusCode.BadRequest));

        var act = async () => await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(ConfidentialClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        AssertNoSecret(thrown, start.FlowState!);
    }

    /// <summary>A grant with no refresh token would produce a partition that works until the access token
    /// expires four hours later, so the flow refuses it and says what to do.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_refuses_a_grant_that_carries_no_refresh_token()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Always(IsToken, _ => Scripted.Json("{\"access_token\":\"t\",\"token_type\":\"bearer\",\"expires_in\":14400}"));

        var act = async () => await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain("refresh token");
        AssertNoSecret(thrown, start.FlowState!);
    }

    [Fact]
    public async Task ExchangeCodeAsync_reports_a_token_endpoint_that_is_down_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        var start = new DropboxOAuthFlow().Start(PublicClient, RedirectUri, State);
        handler.Throw(IsToken, () => new HttpRequestException("no route to host"), times: int.MaxValue);

        var act = async () => await new DropboxOAuthFlow(handler)
            .ExchangeCodeAsync(PublicClient, RedirectUri, Code, start.FlowState, CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    private static string TokenJson(string refreshToken) =>
        $"{{\"access_token\":{Scripted.Quote(DropboxTestClient.AccessToken)},\"token_type\":\"bearer\"," +
        $"\"expires_in\":14400,\"refresh_token\":{Scripted.Quote(refreshToken)}}}";

    private static bool IsToken(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && request.RequestUri is { } uri
        && uri.Host == "api.dropboxapi.com"
        && uri.AbsolutePath == "/oauth2/token";

    private static bool IsAccount(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && request.RequestUri is { } uri
        && uri.Host == "api.dropboxapi.com"
        && uri.AbsolutePath == "/2/users/get_current_account";

    private static void AssertNoSecret(Exception thrown, string verifier)
    {
        var text = thrown.ToString();
        text.Should().NotContain(Code);
        text.Should().NotContain(verifier);
        text.Should().NotContain(DropboxTestClient.RefreshToken);
        text.Should().NotContain(DropboxTestClient.AccessToken);
        text.Should().NotContain(DropboxTestClient.AppSecret);
    }
}
