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

    /// <summary>Builds the provider consent URL. <paramref name="client"/> comes from the partition config
    /// when present, else the server-wide <c>providers.&lt;kind&gt;.*</c> settings;
    /// <paramref name="redirectUri"/> is the CLI's loopback callback; <paramref name="state"/> is the
    /// single-use value the callback must echo back.</summary>
    OAuthStart Start(OAuthClientCredentials client, string redirectUri, string state);

    /// <summary>Exchanges the authorisation code at the provider's token endpoint. Throws
    /// <see cref="StorageAuthException"/> on any OAuth error; neither the message nor any log line ever
    /// contains the code, the client secret or a token.</summary>
    Task<OAuthResult> ExchangeCodeAsync(OAuthClientCredentials client, string redirectUri, string code, CancellationToken ct);
}
