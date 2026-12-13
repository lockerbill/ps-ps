namespace Psps.Core.Abstractions.Storage;

/// <summary>A provider's authorisation-code OAuth flow (DS §7.3, ADR-0020). The SERVER runs both halves: it
/// holds the OAuth client secret and exchanges the authorisation code, while the CLI only opens the browser
/// and relays the code back. Implementations are stateless — everything one call needs is in its arguments —
/// so one instance per provider factory is enough.</summary>
public interface IOAuthFlow
{
    /// <summary>"gdrive" | "onedrive" | "dropbox"; matches the owning
    /// <see cref="IStorageAdapterFactory.ProviderKind"/>.</summary>
    string ProviderKind { get; }

    /// <summary>Whether this flow's OAuth client has a secret at all. True for Drive, whose OAuth client is
    /// confidential; false for OneDrive and Dropbox (ADR-0022), whose desktop application registers only a
    /// public identifier and authenticates with PKCE instead. <see cref="Psps.Core.Services.OAuthClientResolver"/>
    /// only demands a configured secret when this is true.</summary>
    bool RequiresClientSecret => true;

    /// <summary>Builds the provider consent URL. <paramref name="client"/> comes from the partition config
    /// when present, else the server-wide <c>providers.&lt;kind&gt;.*</c> settings;
    /// <paramref name="redirectUri"/> is the CLI's loopback callback; <paramref name="state"/> is the
    /// single-use value the callback must echo back. The returned <see cref="OAuthStart.FlowState"/> — the
    /// PKCE verifier for a public client, null otherwise — travels back into <see cref="ExchangeCodeAsync"/>
    /// unchanged; Core never reads or interprets it.</summary>
    OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state);

    /// <summary>Exchanges the authorisation code at the provider's token endpoint. <paramref name="flowState"/>
    /// is whatever the matching <see cref="Start"/> call returned as <see cref="OAuthStart.FlowState"/> — the
    /// PKCE code verifier for a public client, null otherwise. Throws <see cref="StorageAuthException"/> on
    /// any OAuth error; neither the message nor any log line ever contains the code, the client secret or a
    /// token.</summary>
    Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, string? flowState, CancellationToken ct);
}
