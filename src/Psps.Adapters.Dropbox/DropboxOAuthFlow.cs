using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Adapters.Dropbox;

/// <summary>Dropbox's server half of the authorisation-code flow (DS §7.5, ADR-0020, ADR-0022). The SERVER
/// builds the consent URL and exchanges the code; the CLI only opens a browser at <see cref="Start"/>'s URL
/// and relays the code back.
///
/// <para>Like OneDrive's, this is a PUBLIC client: <see cref="RequiresClientSecret"/> is false, the consent
/// URL carries a PKCE <c>code_challenge</c> (RFC 7636) instead of relying on a secret, and the verifier
/// travels as <see cref="OAuthStart.FlowState"/> to be spent as <c>code_verifier</c> at
/// <see cref="ExchangeCodeAsync"/>. An app set up as a confidential client may still supply a
/// <c>appSecret</c> (<see cref="OAuthClientCredentials.ClientSecret"/>), which — when present — is sent
/// alongside the verifier; Dropbox accepts either for an app registered as a "scoped app" and this flow never
/// has to know which the caller chose.</para>
///
/// <para><c>token_access_type=offline</c> is what asks Dropbox for a refresh token at all: without it the
/// grant is a short-lived (four-hour) access token with nothing to renew it, and the partition would stop
/// working the moment it expired.</para>
///
/// <para>Nothing here ever logs or returns the authorisation code, the app secret, the PKCE verifier or a
/// token. A failure says which OAuth error Dropbox reported and nothing more.</para></summary>
internal sealed class DropboxOAuthFlow(HttpMessageHandler? handler = null) : IOAuthFlow
{
    private const string AuthorizeEndpoint = "https://www.dropbox.com/oauth2/authorize";

    /// <summary>Dropbox's own word on who the grant belongs to — best effort, exactly like OneDrive's
    /// <c>/me</c> call: a Dropbox that will not say must not cost the user the grant they just gave.</summary>
    private const string AccountEndpoint = "users/get_current_account";

    public string ProviderKind => "dropbox";

    public bool RequiresClientSecret => false;

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentException.ThrowIfNullOrEmpty(state);

        var (verifier, challenge) = PkceChallenge.Create();

        var url = AuthorizeEndpoint
            + "?client_id=" + Uri.EscapeDataString(client.ClientId)
            + "&response_type=code"
            + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
            + "&state=" + Uri.EscapeDataString(state)
            + "&token_access_type=offline"
            + "&code_challenge=" + Uri.EscapeDataString(challenge)
            + "&code_challenge_method=S256";

        return new OAuthStart(url, state, verifier);
    }

    /// <summary><paramref name="flowState"/> is the PKCE verifier <see cref="Start"/> minted, spent here as
    /// <c>code_verifier</c>. It is required — every Dropbox flow is a public client, so <see cref="Start"/>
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
            using var request = new HttpRequestMessage(HttpMethod.Post, DropboxConfig.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(fields),
            };

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw AuthFailure(OAuthExchangeErrors.ParseRefusal(response.StatusCode, body));
            }

            token = JsonSerializer.Deserialize<TokenResponse>(body)
                ?? throw new FormatException("the token endpoint returned an empty body.");
        }
        // Not "is not OperationCanceledException": HttpClient reports its OWN timeout as a
        // TaskCanceledException, which IS an OperationCanceledException, and that must still be mapped and
        // thrown as a failure. Only a cancellation the CALLER actually asked for (ct.IsCancellationRequested)
        // is left to propagate unmapped.
        catch (Exception ex) when (!OAuthExchangeErrors.IsCallerCancellation(ex, ct) && ex is not StorageAuthException)
        {
            throw AuthFailure(ex);
        }

        if (token.RefreshToken is not { Length: > 0 } refreshToken)
        {
            throw new StorageAuthException(
                DropboxErrors.Provider,
                "the authorisation flow returned no refresh token: revoke ps-ps' access at " +
                "https://www.dropbox.com/account/connected_apps and authorise the partition again.");
        }

        var accountEmail = token.AccessToken is { Length: > 0 } accessToken
            ? await AccountEmailAsync(http, accessToken, ct).ConfigureAwait(false)
            : null;

        return new OAuthResult(refreshToken, accountEmail);
    }

    /// <summary>Who the grant belongs to, read off the credential that was just minted. A nicety — it is only
    /// ever shown in partition listings — so a Dropbox that will not say must not cost the user the grant: any
    /// failure here answers null rather than throwing, exactly as OneDrive's does.</summary>
    private static async Task<string?> AccountEmailAsync(HttpClient http, string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = DropboxClient.RpcRequest(AccountEndpoint, argument: null);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);

            return StringProperty(document.RootElement, "email");
        }
        catch (Exception ex) when (!OAuthExchangeErrors.IsCallerCancellation(ex, ct))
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

    /// <summary>Every OAuth failure is an authentication failure to the caller (<see cref="OAuthExchangeErrors.ToAuthFailure"/>),
    /// mapped through <see cref="DropboxErrors"/> so the scrubbing is the same one every other Dropbox call
    /// gets.</summary>
    private static StorageAuthException AuthFailure(Exception ex) =>
        OAuthExchangeErrors.ToAuthFailure(DropboxErrors.Map, ex, "exchange the authorisation code");

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);
}
