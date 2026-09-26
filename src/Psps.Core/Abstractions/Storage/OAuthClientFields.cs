namespace Psps.Core.Abstractions.Storage;

/// <summary>The names an OAuth client's id and secret go by — once, for Core, the adapters' schemas and the
/// tests alike.
///
/// <para><b>Provider-neutral names.</b> <see cref="ClientId"/>/<see cref="ClientSecret"/> are what the REST
/// wire contract always carries, whatever the provider (<c>OAuthStartRequest</c>,
/// <c>PspsClient.BeginPartitionOAuthAsync</c>; the CLI's <c>--client-id</c> and <c>--app-key</c> alike), and
/// what a partition's own <c>config_json</c> stores them under for every provider that has no names of its
/// own.</para>
///
/// <para><b>Per-provider aliases.</b> A provider whose config calls them something else is one entry in the
/// alias map — today only Dropbox, whose <c>appKey</c>/<c>appSecret</c> are Dropbox's own terms (DS §7.5,
/// <c>DropboxConfig</c>). <see cref="For"/> answers where the values land in a PARTITION's stored config,
/// which is what <c>OAuthClientResolver</c> reads back on reauth, what the provider's
/// <c>ConfigSchema</c> declares, and what a test fake's schema is derived from.</para></summary>
public static class OAuthClientFields
{
    /// <summary>The wire name of the OAuth client id, and its stored name for an unaliased provider.</summary>
    public const string ClientId = "clientId";

    /// <summary>The wire name of the OAuth client secret, and its stored name for an unaliased provider.</summary>
    public const string ClientSecret = "clientSecret";

    private static readonly Dictionary<string, (string IdField, string SecretField)> Aliases =
        new(StringComparer.Ordinal)
        {
            ["dropbox"] = ("appKey", "appSecret"),
        };

    /// <summary>The config field names <paramref name="providerKind"/> stores its client id and secret under.</summary>
    public static (string IdField, string SecretField) For(string providerKind)
    {
        ArgumentNullException.ThrowIfNull(providerKind);
        return Aliases.TryGetValue(providerKind, out var alias) ? alias : (ClientId, ClientSecret);
    }
}
