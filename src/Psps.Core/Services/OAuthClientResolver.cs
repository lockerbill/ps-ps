using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Options;

namespace Psps.Core.Services;

/// <summary>Works out which OAuth client a flow runs as (DS §7.3): the partition's own
/// <c>clientId</c>/<c>clientSecret</c> when it has them, otherwise the server-wide
/// <c>providers.&lt;kind&gt;.*</c> settings (FS §18). A missing value is a <see cref="ValidationException"/>
/// naming the setting key, because "add a Drive partition without ever configuring an OAuth client" is a
/// setup mistake the user can fix, not a provider failure.
///
/// <para>Config values may be stored encrypted (<c>clientSecret</c> is a secret field), so anything that
/// looks protected is decrypted on the way out. The plaintext lives in an
/// <see cref="OAuthClientCredentials"/> for the length of one flow and is never logged.</para></summary>
internal sealed class OAuthClientResolver(IPspsSettings settings, ISecretProtector protector)
{
    /// <summary><paramref name="secretRequired"/> is the owning <see cref="IOAuthFlow.RequiresClientSecret"/>
    /// — false for OneDrive and Dropbox (ADR-0022), whose desktop application registers no secret at all, so a
    /// missing one there is not a setup mistake to flag.</summary>
    public OAuthClientCredentials Resolve(string providerKind, JsonObject? config, bool secretRequired)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerKind);

        var (idField, secretField) = OAuthClientFields.For(providerKind);
        var (settingId, settingSecret) = FromSettings(providerKind);

        // The provider's own stored field name first (what a reauth's ParseConfig(partition) carries, and
        // what an add's config would carry if the caller set it directly rather than through the OAuth-start
        // wire fields) — then the generic wire name every provider's oauth/start request uses
        // (OAuthStartRequest.ClientId/ClientSecret), which is all a pending add's partialConfig ever has,
        // since a partition does not exist yet to hold the provider-specific one. For every provider but
        // Dropbox the two names are identical, so the second read is a harmless repeat of the first.
        var clientId = ReadString(config, idField) ?? ReadString(config, OAuthClientFields.ClientId) ?? settingId;
        var clientSecret = ReadString(config, secretField) ?? ReadString(config, OAuthClientFields.ClientSecret) ?? settingSecret;

        // Not a secret, so no server-wide fallback and no protector involvement beyond what ReadString does
        // for every field (a no-op here, since a tenant is never stored encrypted): OneDrive is the only
        // provider that reads it, and it is null for everything else.
        var tenant = ReadString(config, "tenant");

        if (string.IsNullOrEmpty(clientId))
        {
            throw new ValidationException(MissingHint("client id", providerKind, idField, OAuthClientFields.ClientId));
        }

        if (secretRequired && string.IsNullOrEmpty(clientSecret))
        {
            throw new ValidationException(MissingHint("client secret", providerKind, secretField, OAuthClientFields.ClientSecret));
        }

        return new OAuthClientCredentials(clientId, clientSecret, tenant);
    }

    /// <summary>What to tell a caller who supplied no client id (or secret). For an aliased provider it names
    /// BOTH spellings: the setting and stored field under the provider's own name (<c>appKey</c>), and the
    /// neutral wire name <c>oauth/start</c> actually carries it as (<c>clientId</c> — which is what the CLI's
    /// <c>--app-key</c> sends). Naming only the first sends a REST caller looking for a request field that
    /// does not exist.</summary>
    private static string MissingHint(string what, string providerKind, string storedField, string wireField) =>
        string.Equals(storedField, wireField, StringComparison.Ordinal)
            ? $"no OAuth {what} for '{providerKind}': set providers.{providerKind}.{storedField} or pass '{storedField}' in the partition config."
            : $"no OAuth {what} for '{providerKind}': set providers.{providerKind}.{storedField}, or send it as '{wireField}' " +
              $"in the oauth/start request (it is stored as '{storedField}' in the partition config).";

    private (string? ClientId, string? ClientSecret) FromSettings(string providerKind)
    {
        var providers = settings.Current.Providers;

        return providerKind switch
        {
            "gdrive" => (providers.Gdrive.ClientId, providers.Gdrive.ClientSecret),
            // OneDrive and Dropbox register only a public application identifier server-wide (FS §18); their
            // secret, where the flow needs one, travels with the partition config. Any other kind is
            // config-only.
            "onedrive" => (providers.Onedrive.ClientId, null),
            "dropbox" => (providers.Dropbox.AppKey, null),
            _ => (null, null),
        };
    }

    private string? ReadString(JsonObject? config, string name)
    {
        if (config is null ||
            !config.TryGetPropertyValue(name, out var node) ||
            node is null ||
            node.GetValueKind() != JsonValueKind.String)
        {
            return null;
        }

        var value = node.GetValue<string>();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return protector.IsProtected(value) ? protector.Unprotect(value) : value;
    }
}
