using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.OneDrive;

/// <summary>OneDrive's server half of the authorisation-code flow (DS §7.3, ADR-0020, ADR-0022). The SERVER
/// builds the consent URL and exchanges the code; the CLI only opens a browser at <see cref="Start"/>'s URL
/// and relays the code back.
///
/// <para>Unlike Drive's, this is a PUBLIC client: <see cref="RequiresClientSecret"/> is false, the consent
/// URL carries a PKCE <c>code_challenge</c> (RFC 7636) instead of relying on a secret, and the verifier
/// travels as <see cref="OAuthStart.FlowState"/> to be spent as <c>code_verifier</c> at
/// <see cref="ExchangeCodeAsync"/>. A confidential registration may still supply a <c>clientSecret</c>
/// (<see cref="OAuthClientCredentials.ClientSecret"/>), which — when present — is sent alongside the
/// verifier; Entra ID accepts either on a public app's registration and this flow never has to know which the
/// caller chose.</para>
///
/// <para>Always authorises against the <c>common</c> tenant (<see cref="OneDriveConfig.DefaultTenant"/>): the
/// application is registered for "Accounts in any organizational directory and personal Microsoft accounts",
/// and a refresh token minted through <c>common</c> is honoured at any tenant's own token endpoint. A
/// partition's own <c>tenant</c> config — what <see cref="RefreshTokenSource"/> uses when refreshing — is a
/// property of the account the grant belongs to, not of how the grant was obtained.</para>
///
/// <para>Nothing here ever logs or returns the authorisation code, the client secret, the PKCE verifier or a
/// token. A failure says which OAuth error Entra ID reported and nothing more.</para></summary>
internal sealed class OneDriveOAuthFlow(HttpMessageHandler? handler = null) : IOAuthFlow
{
    private const string AuthorizeEndpoint = "https://login.microsoftonline.com/{0}/oauth2/v2.0/authorize";
    private const string TokenEndpointFormat = "https://login.microsoftonline.com/{0}/oauth2/v2.0/token";

    /// <summary><c>$select</c> asks for only what the flow needs: <c>mail</c> is filled for a work/school
    /// account and most personal ones; <c>userPrincipalName</c> is always present and is the fallback.</summary>
    private const string MeEndpoint = "https://graph.microsoft.com/v1.0/me?$select=mail,userPrincipalName";

    public string ProviderKind => "onedrive";

    public bool RequiresClientSecret => false;

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(state);

        var (verifier, challenge) = PkceChallenge.Create();

        var url = string.Format(CultureInfo.InvariantCulture, AuthorizeEndpoint, OneDriveConfig.DefaultTenant)
            + "?client_id=" + Uri.EscapeDataString(client.ClientId)
            + "&response_type=code"
            + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
            + "&scope=" + Uri.EscapeDataString(OneDriveClient.Scopes)
            + "&state=" + Uri.EscapeDataString(state)
            + "&code_challenge=" + Uri.EscapeDataString(challenge)
            + "&code_challenge_method=S256";

        return new OAuthStart(url, state, verifier);
    }

    /// <summary><paramref name="flowState"/> is the PKCE verifier <see cref="Start"/> minted, spent here as
    /// <c>code_verifier</c>. It is required — every OneDrive flow is a public client, so <see cref="Start"/>
    /// always produces one — and its absence is a caller bug in the pending-flow store, not an OAuth
    /// error.</summary>
    public async Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(flowState);

        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = client.ClientId,
            ["code_verifier"] = flowState,
        };

        if (client.ClientSecret is { Length: > 0 } secret)
        {
            fields["client_secret"] = secret;
        }

        using var http = CreateHttpClient();
        TokenResponse token;

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                string.Format(CultureInfo.InvariantCulture, TokenEndpointFormat, OneDriveConfig.DefaultTenant))
            {
                Content = new FormUrlEncodedContent(fields),
            };

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw AuthFailure(ParseRefusal(response.StatusCode, body));
            }

            token = JsonSerializer.Deserialize<TokenResponse>(body)
                ?? throw new FormatException("the token endpoint returned an empty body.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StorageAuthException)
        {
            throw AuthFailure(ex);
        }

        if (token.RefreshToken is not { Length: > 0 } refreshToken)
        {
            throw new StorageAuthException(
                OneDriveErrors.Provider,
                "the authorisation flow returned no refresh token: remove ps-ps' access under " +
                "https://account.live.com/consent/Manage (or your organisation's application access page for " +
                "a work or school account) and authorise the partition again.");
        }

        var accountEmail = token.AccessToken is { Length: > 0 } accessToken
            ? await AccountEmailAsync(http, accessToken, ct).ConfigureAwait(false)
            : null;

        return new OAuthResult(refreshToken, accountEmail);
    }

    /// <summary>Who the grant belongs to, read off the credential that was just minted. A nicety — it is only
    /// ever shown in partition listings — so a OneDrive that will not say must not cost the user the grant:
    /// any failure here answers null rather than throwing, exactly as Drive's does.</summary>
    private static async Task<string?> AccountEmailAsync(HttpClient http, string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, MeEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);

            if (StringProperty(document.RootElement, "mail") is { } mail)
            {
                return mail;
            }

            return StringProperty(document.RootElement, "userPrincipalName");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private HttpClient CreateHttpClient() =>
        handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);

    private static RefreshTokenRefusedException ParseRefusal(HttpStatusCode status, string body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<TokenErrorResponse>(body);
            return new RefreshTokenRefusedException(error?.Error, error?.ErrorDescription, (int)status);
        }
        catch (JsonException)
        {
            return new RefreshTokenRefusedException(null, body, (int)status);
        }
    }

    /// <summary>Every OAuth failure is an authentication failure to the caller, whatever shape it arrived in
    /// — a refused code, a token endpoint that is down, a body that is not JSON. The mapping is
    /// <see cref="OneDriveErrors"/>'s, so the scrubbing is the same one every other OneDrive call gets; a
    /// mapping that comes back as something else is re-stated as an auth failure, because that is what
    /// <see cref="IOAuthFlow.ExchangeCodeAsync"/> promises.</summary>
    private static StorageAuthException AuthFailure(Exception ex)
    {
        var mapped = OneDriveErrors.Map(ex, "exchange the authorisation code");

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

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);

    private sealed record TokenErrorResponse(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? ErrorDescription);
}
