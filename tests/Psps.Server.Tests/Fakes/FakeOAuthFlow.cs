using Psps.Core.Abstractions.Storage;

namespace Psps.Server.Tests.Fakes;

/// <summary>An <see cref="IOAuthFlow"/> with no provider behind it, so the server's OAuth routes and the
/// CLI's loopback listener can be driven end to end without a browser or a Google project.
/// <see cref="Start"/> builds a URL that echoes the state and the redirect back — which is exactly what the
/// CLI tests need in order to play the browser themselves — and <see cref="ExchangeCodeAsync"/> accepts one
/// code and refuses everything else the way a real token endpoint does.</summary>
public sealed class FakeOAuthFlow(string providerKind) : IOAuthFlow
{
    /// <summary>The authorisation code <see cref="ExchangeCodeAsync"/> accepts.</summary>
    public const string GoodCode = "ok";

    /// <summary>The account a successful exchange says the grant belongs to.</summary>
    public const string AccountEmail = "user@example.com";

    public string ProviderKind { get; } = providerKind;

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);

        return new OAuthStart(
            $"https://fake.example/authorize?state={Uri.EscapeDataString(state)}&redirect={Uri.EscapeDataString(redirectUri)}",
            state);
    }

    public Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);

        return string.Equals(code, GoodCode, StringComparison.Ordinal)
            ? Task.FromResult(new OAuthResult("rt-" + code, AccountEmail))
            : throw new StorageAuthException(ProviderKind, "the authorisation code was refused");
    }
}
