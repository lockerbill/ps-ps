using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Server.Tests.Fakes;

/// <summary>An <see cref="IOAuthFlow"/> with no provider behind it, so the server's OAuth routes and the
/// CLI's loopback listener can be driven end to end without a browser or a Google project.
/// <see cref="Start"/> builds a URL that echoes the state and the redirect back — which is exactly what the
/// CLI tests need in order to play the browser themselves — and <see cref="ExchangeCodeAsync"/> accepts one
/// code and refuses everything else the way a real token endpoint does.
///
/// <para><paramref name="publicClient"/> stands in for OneDrive/Dropbox (ADR-0022): <see cref="RequiresClientSecret"/>
/// answers false, and <see cref="Start"/> adds a PKCE challenge to the URL and returns the verifier it minted
/// as <see cref="OAuthStart.FlowState"/> — recorded here as <see cref="LastVerifier"/> so a test can assert
/// that value never reaches the wire.</para>
///
/// <para><see cref="OAuthClientCredentials.Tenant"/>, when the caller supplied one, is echoed into the URL as
/// <c>&amp;tenant=…</c> — not because this fake authorises against anything, but so a CLI test can assert that
/// <c>--tenant</c> really reached <see cref="Start"/> and not merely the create request (the real
/// <c>OneDriveOAuthFlow</c> puts it in the URL path instead; a query parameter is simpler here and just as
/// provable).</para></summary>
public sealed class FakeOAuthFlow(string providerKind, bool publicClient = false) : IOAuthFlow
{
    /// <summary>The authorisation code <see cref="ExchangeCodeAsync"/> accepts.</summary>
    public const string GoodCode = "ok";

    /// <summary>The account a successful exchange says the grant belongs to.</summary>
    public const string AccountEmail = "user@example.com";

    public string ProviderKind { get; } = providerKind;

    public bool RequiresClientSecret => !publicClient;

    /// <summary>A tenant <see cref="Start"/> refuses the way <c>OneDriveOAuthFlow</c> refuses a malformed one:
    /// a non-auth <see cref="StorageException"/>, which the server answers as a 400.</summary>
    public const string RefusedTenant = "refused-tenant";

    /// <summary>The state the last <see cref="Start"/> call was handed — recorded BEFORE anything can throw, so
    /// a test can hold on to the state of a flow whose start was refused and prove it was discarded.</summary>
    public string? LastStartedState { get; private set; }

    /// <summary>The PKCE verifier the last <see cref="Start"/> call minted, for a <paramref name="publicClient"/>
    /// flow. Null until then, and always null for a confidential one.</summary>
    public string? LastVerifier { get; private set; }

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        LastStartedState = state;

        if (string.Equals(client.Tenant, RefusedTenant, StringComparison.Ordinal))
        {
            throw new StorageException(ProviderKind, "'tenant' is not a valid Entra ID authority.");
        }

        var url = $"https://fake.example/authorize?state={Uri.EscapeDataString(state)}&redirect={Uri.EscapeDataString(redirectUri)}";

        if (client.Tenant is { Length: > 0 } tenant)
        {
            url += $"&tenant={Uri.EscapeDataString(tenant)}";
        }

        if (!publicClient)
        {
            return new OAuthStart(url, state);
        }

        var (verifier, challenge) = PkceChallenge.Create();
        LastVerifier = verifier;
        return new OAuthStart($"{url}&code_challenge={Uri.EscapeDataString(challenge)}&code_challenge_method=S256", state, verifier);
    }

    public Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        return string.Equals(code, GoodCode, StringComparison.Ordinal)
            ? Task.FromResult(new OAuthResult("rt-" + code, AccountEmail))
            : throw new StorageAuthException(ProviderKind, "the authorisation code was refused");
    }
}
