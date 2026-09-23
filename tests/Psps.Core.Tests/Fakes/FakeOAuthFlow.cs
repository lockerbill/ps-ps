using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;

namespace Psps.Core.Tests.Fakes;

/// <summary>An <see cref="IOAuthFlow"/> with no provider behind it: <see cref="Start"/> builds a URL that
/// echoes back everything a test wants to assert on, and <see cref="ExchangeCodeAsync"/> turns the one code
/// it accepts into a refresh token and fails everything else the way a real provider does (an OAuth error is
/// a <see cref="StorageAuthException"/>). <paramref name="publicClient"/> stands in for OneDrive/Dropbox
/// (ADR-0022): <see cref="RequiresClientSecret"/> answers false and <see cref="Start"/> hands out a PKCE
/// challenge, recording the verifier it minted as <see cref="FlowState"/>.</summary>
internal sealed class FakeOAuthFlow(string providerKind = "fake", bool publicClient = false) : IOAuthFlow
{
    /// <summary>The authorisation code <see cref="ExchangeCodeAsync"/> accepts; anything else is refused.</summary>
    public const string GoodCode = "ok";

    public string ProviderKind { get; } = providerKind;

    public bool RequiresClientSecret => !publicClient;

    /// <summary>The client credentials each call was given, in call order — so a test can prove which client
    /// the flow actually ran as without the values ever appearing in an assertion message by accident.</summary>
    public List<OAuthClientCredentials> Clients { get; } = [];

    /// <summary>The <c>flowState</c> each <see cref="ExchangeCodeAsync"/> call was given, in call order.</summary>
    public List<string?> ExchangeFlowStates { get; } = [];

    /// <summary>The PKCE verifier the last <see cref="Start"/> call minted, for a <paramref name="publicClient"/>
    /// flow. Null until then, and always null for a confidential one.</summary>
    public string? FlowState { get; private set; }

    public int ExchangeCalls { get; private set; }

    /// <summary>When set, <see cref="Start"/> throws this instead of building a URL — the carried item from
    /// M10.6's review (M10.9 fix round 1): a real flow's <c>Start</c> can refuse a malformed value (OneDrive's
    /// tenant) before any request goes out, and <c>PartitionService.BeginOAuthAsync</c>/<c>BeginReauthAsync</c>
    /// have to map a non-auth <see cref="StorageException"/> from it to a 400, not a bare 502.</summary>
    public Func<Exception>? StartThrows { get; set; }

    public OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state)
    {
        ArgumentNullException.ThrowIfNull(client);
        Clients.Add(client);

        if (StartThrows is { } factory)
        {
            throw factory();
        }

        var url = $"https://fake.example/authorize?state={Uri.EscapeDataString(state)}&redirect={Uri.EscapeDataString(redirectUri)}";

        if (!publicClient)
        {
            return new OAuthStart(url, state);
        }

        var (verifier, challenge) = PkceChallenge.Create();
        FlowState = verifier;
        return new OAuthStart($"{url}&code_challenge={Uri.EscapeDataString(challenge)}&code_challenge_method=S256", state, verifier);
    }

    public Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        Clients.Add(client);
        ExchangeFlowStates.Add(flowState);
        ExchangeCalls++;

        return string.Equals(code, GoodCode, StringComparison.Ordinal)
            ? Task.FromResult(new OAuthResult("rt-" + code, "user@example.com"))
            : throw new StorageAuthException(ProviderKind, "the authorisation code was refused");
    }
}
