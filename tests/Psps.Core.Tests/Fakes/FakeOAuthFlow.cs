using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Tests.Fakes;

/// <summary>An <see cref="IOAuthFlow"/> with no provider behind it: <see cref="Start"/> builds a URL that
/// echoes back everything a test wants to assert on, and <see cref="ExchangeCodeAsync"/> turns the one code
/// it accepts into a refresh token and fails everything else the way a real provider does (an OAuth error is
/// a <see cref="StorageAuthException"/>).</summary>
internal sealed class FakeOAuthFlow(string providerKind = "fake") : IOAuthFlow
{
    /// <summary>The authorisation code <see cref="ExchangeCodeAsync"/> accepts; anything else is refused.</summary>
    public const string GoodCode = "ok";

    public string ProviderKind { get; } = providerKind;

    /// <summary>The client credentials each call was given, in call order — so a test can prove which client
    /// the flow actually ran as without the values ever appearing in an assertion message by accident.</summary>
    public List<OAuthClientCredentials> Clients { get; } = [];

    public int ExchangeCalls { get; private set; }

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        Clients.Add(client);

        return new OAuthStart(
            $"https://fake.example/authorize?state={Uri.EscapeDataString(state)}&redirect={Uri.EscapeDataString(redirectUri)}",
            state);
    }

    public Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        Clients.Add(client);
        ExchangeCalls++;

        return string.Equals(code, GoodCode, StringComparison.Ordinal)
            ? Task.FromResult(new OAuthResult("rt-" + code, "user@example.com"))
            : throw new StorageAuthException(ProviderKind, "the authorisation code was refused");
    }
}
