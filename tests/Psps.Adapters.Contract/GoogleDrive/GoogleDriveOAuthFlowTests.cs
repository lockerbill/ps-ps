using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>The server half of Drive's authorisation-code flow (DS §7.3, ADR-0020): the consent URL the CLI
/// opens, and the code exchange the server runs because only the server holds the OAuth client secret.
///
/// <para>The authorisation code, the client secret and the tokens are all canaries here: none of them may
/// appear in a message or an exception, whatever the provider answers.</para></summary>
public sealed class GoogleDriveOAuthFlowTests
{
    private const string RedirectUri = "http://127.0.0.1:53312/";
    private const string State = "st_01JQZ8V9";
    private const string Code = "CANARY-authorisation-code-4/0Ab";

    private static readonly OAuthClientCredentials Client =
        new(GoogleDriveTestClient.ClientId, GoogleDriveTestClient.ClientSecret);

    [Fact]
    public void The_provider_kind_matches_the_factory()
    {
        new GoogleDriveOAuthFlow().ProviderKind.Should().Be("gdrive");
    }

    /// <summary><c>access_type=offline</c> and <c>prompt=consent</c> are what make Google hand back a
    /// refresh token at all — and hand back a NEW one even when the user has already granted the app, which
    /// is the case that bites on a re-authorisation.</summary>
    [Fact]
    public void Start_builds_a_consent_url_that_asks_for_a_refresh_token()
    {
        var start = new GoogleDriveOAuthFlow().Start(Client, RedirectUri, State);

        start.State.Should().Be(State);

        var url = new Uri(start.AuthorizationUrl);
        url.Host.Should().Be("accounts.google.com");

        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        query["client_id"].Should().Be(GoogleDriveTestClient.ClientId);
        query["redirect_uri"].Should().Be(RedirectUri);
        query["state"].Should().Be(State);
        query["response_type"].Should().Be("code");
        query["access_type"].Should().Be("offline");
        query["prompt"].Should().Be("consent");

        // The full drive scope, not drive.file: a rescan has to see files the user put there by other means
        // (FS §8.2), and drive.file only ever shows what this app created.
        query["scope"].Should().Be("https://www.googleapis.com/auth/drive");
    }

    [Fact]
    public void Start_never_puts_the_client_secret_in_the_url()
    {
        var start = new GoogleDriveOAuthFlow().Start(Client, RedirectUri, State);

        start.AuthorizationUrl.Should().NotContain(GoogleDriveTestClient.ClientSecret);
    }

    [Fact]
    public async Task ExchangeCodeAsync_returns_the_refresh_token_and_the_account_it_belongs_to()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json(
                $"{{\"access_token\":{Scripted.Quote(GoogleDriveTestClient.AccessToken)},\"token_type\":\"Bearer\"," +
                $"\"expires_in\":3600,\"refresh_token\":{Scripted.Quote(GoogleDriveTestClient.RefreshToken)}}}"));
        handler.Always(
            GoogleDriveTestClient.IsAbout,
            _ => Scripted.Json(GoogleDriveTestClient.AboutJson(null, null, "someone@example.com")));

        var result = await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        result.RefreshToken.Should().Be(GoogleDriveTestClient.RefreshToken);
        result.AccountEmail.Should().Be("someone@example.com");

        var token = handler.RequestsMatching(request => request.Uri.Host.Contains("oauth2", StringComparison.Ordinal))
            .Should().ContainSingle().Which;
        token.BodyText.Should().Contain("grant_type=authorization_code");
        token.BodyText.Should().Contain(Uri.EscapeDataString(Code));

        var about = handler.RequestsMatching(request => request.Path.EndsWith("/drive/v3/about", StringComparison.Ordinal))
            .Should().ContainSingle().Which;
        about.QueryValue("fields").Should().Be("user");
    }

    /// <summary>The account email is a nicety — it is only shown in partition listings. A Drive that will
    /// not say who it belongs to must not cost the user the grant they just gave.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_still_succeeds_when_the_account_cannot_be_named()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json(
                $"{{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600," +
                $"\"refresh_token\":{Scripted.Quote(GoogleDriveTestClient.RefreshToken)}}}"));
        handler.Always(GoogleDriveTestClient.IsAbout, _ => Scripted.Error(HttpStatusCode.Forbidden, "insufficientPermissions"));

        var result = await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        result.RefreshToken.Should().Be(GoogleDriveTestClient.RefreshToken);
        result.AccountEmail.Should().BeNull();
    }

    [Fact]
    public async Task ExchangeCodeAsync_reports_a_refused_code_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json(
                "{\"error\":\"invalid_grant\",\"error_description\":\"Malformed auth code.\"}",
                HttpStatusCode.BadRequest));

        var act = async () => await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Provider.Should().Be("gdrive");
        thrown.Message.Should().Contain("invalid_grant");
        AssertNoSecret(thrown);
    }

    /// <summary>Google omits the refresh token when it decides the app already has one. Storing the grant
    /// without it would produce a partition that works until the access token expires an hour later, so the
    /// flow refuses it and says what to do.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_refuses_a_grant_that_carries_no_refresh_token()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json("{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600}"));

        var act = async () => await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain("refresh token");
        AssertNoSecret(thrown);
    }

    [Fact]
    public async Task ExchangeCodeAsync_reports_a_token_endpoint_that_is_down_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        handler.Throw(GoogleDriveTestClient.IsToken, () => new HttpRequestException("no route to host"), times: int.MaxValue);

        var act = async () => await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    /// <summary>HttpClient reports its OWN timeout as a <see cref="TaskCanceledException"/>, which is an
    /// <see cref="OperationCanceledException"/> although the caller cancelled nothing. For the account-email
    /// lookup that is just one more way a Drive can fail to say who it belongs to: the grant still stands.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_still_succeeds_when_the_account_lookup_times_out()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            GoogleDriveTestClient.IsToken,
            _ => Scripted.Json(
                $"{{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600," +
                $"\"refresh_token\":{Scripted.Quote(GoogleDriveTestClient.RefreshToken)}}}"));
        handler.Throw(GoogleDriveTestClient.IsAbout, () => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."), times: int.MaxValue);

        var result = await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        result.RefreshToken.Should().Be(GoogleDriveTestClient.RefreshToken);
        result.AccountEmail.Should().BeNull();
    }

    /// <summary>The same timeout on the token endpoint is an auth failure like any other failed exchange,
    /// not a cancellation the caller never asked for.</summary>
    [Fact]
    public async Task ExchangeCodeAsync_reports_a_token_endpoint_timeout_as_an_auth_failure()
    {
        var handler = new ScriptedHandler();
        handler.Throw(GoogleDriveTestClient.IsToken, () => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."), times: int.MaxValue);

        var act = async () => await new GoogleDriveOAuthFlow(new ScriptedHttpClientFactory(handler))
            .ExchangeCodeAsync(Client, RedirectUri, Code, null, CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    private static void AssertNoSecret(Exception thrown)
    {
        var text = thrown.ToString();
        text.Should().NotContain(Code);
        text.Should().NotContain(GoogleDriveTestClient.ClientSecret);
        text.Should().NotContain(GoogleDriveTestClient.RefreshToken);
    }
}
