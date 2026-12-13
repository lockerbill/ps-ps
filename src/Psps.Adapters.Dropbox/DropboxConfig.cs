using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.Dropbox;

/// <summary>Parsed shape of a dropbox partition's <c>config_json</c> (DS §7.5):
/// <c>{ "appKey"?: "...", "appSecret"?: "...", "refreshToken": "...", "accountEmail"?: "..." }</c>.
///
/// <para><c>appKey</c> falls back to the server-wide <see cref="DropboxOptions"/>
/// (<c>providers.dropbox.appKey</c>), which is the normal setup: one scoped app of the user's own, many
/// Dropbox accounts on it. <c>appSecret</c> has NO server-wide fallback and is normally absent: ps-ps
/// authorises with PKCE, so a desktop install never needs the app's secret (ADR-0022). It is still accepted
/// per partition for an app that was set up as a confidential client.</para>
///
/// <para>Nothing here ever reaches a log or an exception message: <see cref="AppSecret"/> and
/// <see cref="RefreshToken"/> are the partition's secret fields, so parse failures name the field, never its
/// value.</para></summary>
internal sealed record DropboxConfig(string AppKey, string? AppSecret, string RefreshToken, string? AccountEmail)
{
    /// <summary>Dropbox's OAuth 2 token endpoint, where <see cref="Psps.Core.Auth.RefreshTokenSource"/>
    /// spends the refresh token. The same for every account, unlike Entra's per-tenant one.</summary>
    public static Uri TokenEndpoint { get; } = new("https://api.dropboxapi.com/oauth2/token");

    public static DropboxConfig Parse(JsonObject config, DropboxOptions fallback)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(fallback);

        var appKey = OptionalString(config, "appKey") ?? NonEmpty(fallback.AppKey)
            ?? throw Missing("appKey", "set it on the partition or as providers.dropbox.appKey");
        var refreshToken = OptionalString(config, "refreshToken")
            ?? throw Missing("refreshToken", "re-run the OAuth flow for this partition");

        return new DropboxConfig(
            appKey,
            OptionalString(config, "appSecret"),
            refreshToken,
            OptionalString(config, "accountEmail"));
    }

    /// <summary>Names the field and what to do about it, and never quotes the value: two of these fields are
    /// secrets, and a wrong-typed one is still a value somebody typed.</summary>
    private static StorageException Missing(string name, string remedy) =>
        new(DropboxErrors.Provider, $"config '{name}' is required: {remedy}.");

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? OptionalString(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException(DropboxErrors.Provider, $"config '{name}' must be a string.");
        }

        var value = node.GetValue<string>();
        return value.Length == 0 ? null : value;
    }
}
