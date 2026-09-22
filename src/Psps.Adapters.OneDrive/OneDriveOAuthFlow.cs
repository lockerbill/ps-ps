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
/// <para>Authorises against <see cref="OAuthClientCredentials.Tenant"/> when the caller named one — a
/// single-tenant registration (which refuses <c>common</c> with <c>AADSTS50194</c>) or a personal-account-only
/// one (which needs <c>consumers</c>) both need their own authority in the URL, not the default one — and
/// falls back to the <c>common</c> tenant (<see cref="OneDriveConfig.DefaultTenant"/>) otherwise: the
/// application is registered for "Accounts in any organizational directory and personal Microsoft accounts",
/// and a refresh token minted through <c>common</c> is honoured at any tenant's own token endpoint. Both halves
/// of one flow — <see cref="Start"/> and the matching <see cref="ExchangeCodeAsync"/> — resolve the tenant the
/// same way, from the same <see cref="OAuthClientCredentials"/> the caller resolved once (DS §7.3): on
/// <c>partition add</c>, from the pending flow's partial config (the caller's <c>--tenant</c>, carried through
/// <c>POST /v1/partitions/oauth/start</c> before a partition exists to hold it); on <c>reauth</c>, from the
/// partition's own stored config, which is also what <see cref="RefreshTokenSource"/> reads later. The value
/// is untrusted input that becomes a URL path segment, so it is validated the same way
/// <see cref="OneDriveConfig.IsValidTenant"/> validates it for a partition already built, and refused —
/// without being echoed back — rather than escaped.</para>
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

        var tenant = ResolveTenant(client.Tenant);
        var (verifier, challenge) = PkceChallenge.Create();

        var url = string.Format(CultureInfo.InvariantCulture, AuthorizeEndpoint, tenant)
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

        var tenant = ResolveTenant(client.Tenant);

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
                string.Format(CultureInfo.InvariantCulture, TokenEndpointFormat, tenant))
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
        // Not "is not OperationCanceledException": HttpClient reports its OWN timeout as a
        // TaskCanceledException, which IS an OperationCanceledException, and that must still be mapped and
        // thrown as a failure. Only a cancellation the CALLER actually asked for (ct.IsCancellationRequested)
        // is left to propagate unmapped.
        catch (Exception ex) when (!IsCallerCancellation(ex, ct) && ex is not StorageAuthException)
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
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="ex"/> is the CALLER's own cancellation rather than a transport
    /// timeout: <see cref="System.Threading.Tasks.TaskCanceledException"/> (what <see cref="HttpClient"/>
    /// throws for both) is always an <see cref="OperationCanceledException"/>, so the only way to tell them
    /// apart is whether the token this flow was given is the one that fired.</summary>
    private static bool IsCallerCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && ct.IsCancellationRequested;

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private HttpClient CreateHttpClient() =>
        handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);

    /// <summary>The tenant this call authorises against: the caller's, when it named one and it is shaped
    /// like an authority Entra will actually route to, else <see cref="OneDriveConfig.DefaultTenant"/>. The
    /// value becomes a URL path segment (<see cref="AuthorizeEndpoint"/>/<see cref="TokenEndpointFormat"/>),
    /// so a bad one is refused here — before it reaches a request — rather than escaped and sent on; the
    /// message never repeats it, since it arrived as unvalidated input from a partition config or a CLI
    /// flag.</summary>
    private static string ResolveTenant(string? tenant)
    {
        if (string.IsNullOrEmpty(tenant))
        {
            return OneDriveConfig.DefaultTenant;
        }

        if (!OneDriveConfig.IsValidTenant(tenant))
        {
            throw new StorageException(
                OneDriveErrors.Provider,
                "the configured OneDrive tenant is not a valid Entra ID authority (letters, digits, '.' or '-' only).");
        }

        return tenant;
    }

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
