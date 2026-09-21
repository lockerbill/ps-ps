using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;
using Psps.Core.Abstractions.Storage;
using GoogleHttp = Google.Apis.Http;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Drive's server half of the authorisation-code flow (DS §7.3, ADR-0020). The SERVER holds the
/// OAuth client secret and exchanges the code; the CLI only opens a browser at
/// <see cref="Start"/>'s URL and relays the code back.
///
/// <para>Stateless: everything a call needs is in its arguments, so the factory keeps one instance. The
/// <see cref="GoogleHttp.IHttpClientFactory"/> is an injection point for tests only — in production it is
/// null and the library builds its own client.</para>
///
/// <para>Nothing here ever logs or returns the authorisation code, the client secret or a token. A failure
/// says which OAuth error Google reported and nothing more.</para></summary>
internal sealed class GoogleDriveOAuthFlow(GoogleHttp.IHttpClientFactory? httpClientFactory = null) : IOAuthFlow
{
    /// <summary>Google only issues a refresh token for an <c>offline</c> grant, and only re-issues one when
    /// the consent screen is forced. Without <c>prompt=consent</c> a user who has already authorised the app
    /// gets an access token and no refresh token, and the partition would stop working an hour later.</summary>
    private const string OfflineAccess = "offline";

    private const string ForceConsent = "consent";

    public string ProviderKind => "gdrive";

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(state);
        var clientSecret = client.ClientSecret;
        ArgumentException.ThrowIfNullOrEmpty(clientSecret);

        using var flow = GoogleDriveClient.CreateFlow(client.ClientId, clientSecret, httpClientFactory);

        // GoogleAuthorizationCodeFlow always builds a Google request URL; the cast is what makes the
        // Google-only parameters below reachable, and a library that ever stopped doing so has to fail
        // loudly rather than quietly hand out a grant with no refresh token.
        var request = (GoogleAuthorizationCodeRequestUrl)flow.CreateAuthorizationCodeRequest(redirectUri);
        request.AccessType = OfflineAccess;
        request.Prompt = ForceConsent;
        request.State = state;

        return new OAuthStart(request.Build().ToString(), state);
    }

    /// <summary><paramref name="flowState"/> is ignored: Drive's OAuth client is confidential, so
    /// <see cref="Start"/> never produces a PKCE verifier for it to carry.</summary>
    public async Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(code);
        var clientSecret = client.ClientSecret;
        ArgumentException.ThrowIfNullOrEmpty(clientSecret);

        using var flow = GoogleDriveClient.CreateFlow(client.ClientId, clientSecret, httpClientFactory);

        TokenResponse token;
        try
        {
            token = await flow.ExchangeCodeForTokenAsync("user", code, redirectUri, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw AuthFailure(ex);
        }

        if (token?.RefreshToken is not { Length: > 0 })
        {
            throw new StorageAuthException(
                GoogleDriveErrors.Provider,
                "the authorisation flow returned no refresh token: revoke ps-ps' access at " +
                "https://myaccount.google.com/permissions and authorise the partition again.");
        }

        return new OAuthResult(token.RefreshToken, await AccountEmailAsync(flow, token, ct).ConfigureAwait(false));
    }

    /// <summary>Who the grant belongs to, on the credential that was just minted. A nicety — it is only ever
    /// shown in partition listings — so a Drive that will not say must not cost the user the grant: any
    /// failure here answers null rather than throwing.</summary>
    private async Task<string?> AccountEmailAsync(GoogleAuthorizationCodeFlow flow, TokenResponse token, CancellationToken ct)
    {
        try
        {
            var credential = new UserCredential(flow, "user", token);

            using var service = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                HttpClientFactory = httpClientFactory,
                ApplicationName = GoogleDriveClient.ApplicationName,
                DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None,
            });

            var request = service.About.Get();
            request.Fields = "user";
            var about = await request.ExecuteAsync(ct).ConfigureAwait(false);

            return about?.User?.EmailAddress is { Length: > 0 } email ? email : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Every OAuth failure is an authentication failure to the caller, whatever shape it arrived in
    /// — a refused code, a token endpoint that is down, a socket that never connected. The mapping is
    /// <see cref="GoogleDriveErrors"/>' so the scrubbing is the same one every other Drive call gets; a
    /// mapping that comes back as something else is re-stated as an auth failure, because that is what
    /// <see cref="IOAuthFlow.ExchangeCodeAsync"/> promises.</summary>
    private static StorageAuthException AuthFailure(Exception ex)
    {
        var mapped = GoogleDriveErrors.Map(ex, "exchange the authorisation code");

        if (mapped is StorageAuthException auth)
        {
            return auth;
        }

        var restated = new StorageAuthException(
            mapped.Provider, mapped.Message, mapped.ProviderStatus, mapped.ProviderMessage, mapped.InnerException);

        foreach (var key in mapped.Data.Keys)
        {
            restated.Data[key] = mapped.Data[key];
        }

        return restated;
    }
}
