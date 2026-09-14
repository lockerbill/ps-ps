using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Parsed shape of a gdrive partition's <c>config_json</c> (DS §7.3):
/// <c>{ "clientId"?: "...", "clientSecret"?: "...", "refreshToken": "...", "rootFolderId"?: "...",
/// "accountEmail"?: "..." }</c>.
///
/// <para><c>clientId</c> and <c>clientSecret</c> fall back to the server-wide
/// <see cref="GdriveOptions"/> (<c>providers.gdrive.*</c>), which is the normal setup: one OAuth client of
/// the user's own, many Drive accounts. A partition may still carry its own pair — a second Google Cloud
/// project, or a client whose quota should not be shared — and what the partition says wins.</para>
///
/// <para>Nothing here ever reaches a log or an exception message: <see cref="ClientSecret"/> and
/// <see cref="RefreshToken"/> are the partition's secret fields, so parse failures name the field, never its
/// value.</para></summary>
internal sealed record GoogleDriveConfig(
    string ClientId,
    string ClientSecret,
    string RefreshToken,
    string? RootFolderId,
    string? AccountEmail)
{
    /// <summary>Drive's own name for "My Drive": the default parent the partition's root folder is created
    /// under when the config names no <c>rootFolderId</c>.</summary>
    public const string MyDriveFolderId = "root";

    public static GoogleDriveConfig Parse(JsonObject config, GdriveOptions fallback)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(fallback);

        var clientId = OptionalString(config, "clientId") ?? NonEmpty(fallback.ClientId)
            ?? throw Missing("clientId", "set it on the partition or as providers.gdrive.clientId");
        var clientSecret = OptionalString(config, "clientSecret") ?? NonEmpty(fallback.ClientSecret)
            ?? throw Missing("clientSecret", "set it on the partition or as providers.gdrive.clientSecret");
        var refreshToken = OptionalString(config, "refreshToken")
            ?? throw Missing("refreshToken", "re-run the OAuth flow for this partition");

        return new GoogleDriveConfig(
            clientId,
            clientSecret,
            refreshToken,
            OptionalString(config, "rootFolderId"),
            OptionalString(config, "accountEmail"));
    }

    /// <summary>Names the field and what to do about it, and never quotes the value: two of these fields are
    /// secrets, and a wrong-typed one is still a value somebody typed.</summary>
    private static StorageException Missing(string name, string remedy) =>
        new(GoogleDriveErrors.Provider, $"config '{name}' is required: {remedy}.");

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? OptionalString(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException(GoogleDriveErrors.Provider, $"config '{name}' must be a string.");
        }

        var value = node.GetValue<string>();
        return value.Length == 0 ? null : value;
    }
}
