using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.OneDrive;

/// <summary>Parsed shape of a onedrive partition's <c>config_json</c> (DS §7.4):
/// <c>{ "clientId"?: "...", "clientSecret"?: "...", "refreshToken": "...", "driveId"?: "...",
/// "driveType"?: "...", "accountEmail"?: "...", "tenant"?: "..." }</c>.
///
/// <para><c>clientId</c> falls back to the server-wide <see cref="OnedriveOptions"/>
/// (<c>providers.onedrive.clientId</c>), which is the normal setup: one application registration of the
/// user's own, many Microsoft accounts on it. <c>clientSecret</c> has NO server-wide fallback and is
/// normally absent: the desktop application ps-ps registers is a PUBLIC client that authenticates the code
/// exchange with PKCE instead (ADR-0022). It is still accepted per partition, for the confidential
/// registration a tenant admin may insist on.</para>
///
/// <para><c>driveId</c> and <c>driveType</c> are what let <see cref="OneDriveAdapterFactory"/> skip the
/// drive probe: naming both says which drive and which hash it speaks, which is everything the probe would
/// have learnt.</para>
///
/// <para>Nothing here ever reaches a log or an exception message: <see cref="ClientSecret"/> and
/// <see cref="RefreshToken"/> are the partition's secret fields, so parse failures name the field, never its
/// value.</para></summary>
internal sealed partial record OneDriveConfig(
    string ClientId,
    string? ClientSecret,
    string RefreshToken,
    string? DriveId,
    string? DriveType,
    string? AccountEmail,
    string Tenant)
{
    /// <summary>The multi-tenant authority: personal Microsoft accounts and any organisational directory.
    /// A partition on a single-tenant registration names its own tenant instead.</summary>
    public const string DefaultTenant = "common";

    /// <summary>Entra ID's v2 token endpoint for this partition's authority — where
    /// <see cref="Psps.Core.Auth.RefreshTokenSource"/> spends the refresh token.</summary>
    public Uri TokenEndpoint => new($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token");

    public static OneDriveConfig Parse(JsonObject config, OnedriveOptions fallback)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(fallback);

        var clientId = OptionalString(config, "clientId") ?? NonEmpty(fallback.ClientId)
            ?? throw Missing("clientId", "set it on the partition or as providers.onedrive.clientId");
        var refreshToken = OptionalString(config, "refreshToken")
            ?? throw Missing("refreshToken", "re-run the OAuth flow for this partition");
        var tenant = OptionalString(config, "tenant") ?? DefaultTenant;

        if (!IsValidTenant(tenant))
        {
            throw new StorageException(
                OneDriveErrors.Provider,
                "config 'tenant' is not a valid Entra ID authority (letters, digits, '.' or '-' only).");
        }

        return new OneDriveConfig(
            clientId,
            OptionalString(config, "clientSecret"),
            refreshToken,
            OptionalString(config, "driveId"),
            OptionalString(config, "driveType"),
            OptionalString(config, "accountEmail"),
            tenant);
    }

    /// <summary>Whether <paramref name="tenant"/> is safe to splice into a Graph URL path segment
    /// (<c>https://login.microsoftonline.com/{tenant}/oauth2/v2.0/…</c>) — an Entra tenant id (a GUID), a
    /// verified domain (<c>contoso.onmicrosoft.com</c>) or one of the fixed authorities
    /// (<c>common</c>/<c>organizations</c>/<c>consumers</c>) all match; anything else is refused rather than
    /// escaped, because this value is never a name a display owes correctness to — it is routing
    /// information, and the failure mode of getting it wrong is a request to a host or path nobody
    /// configured. Shared with <see cref="Psps.Adapters.OneDrive.OneDriveOAuthFlow"/>, which checks the same
    /// thing before a partition — and therefore this validation — exists at all.</summary>
    internal static bool IsValidTenant(string tenant) =>
        !string.IsNullOrEmpty(tenant) && tenant.Length <= 100 && TenantPattern().IsMatch(tenant);

    [GeneratedRegex("^[A-Za-z0-9.-]+$")]
    private static partial Regex TenantPattern();

    /// <summary>Names the field and what to do about it, and never quotes the value: two of these fields are
    /// secrets, and a wrong-typed one is still a value somebody typed.</summary>
    private static StorageException Missing(string name, string remedy) =>
        new(OneDriveErrors.Provider, $"config '{name}' is required: {remedy}.");

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? OptionalString(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException(OneDriveErrors.Provider, $"config '{name}' must be a string.");
        }

        var value = node.GetValue<string>();
        return value.Length == 0 ? null : value;
    }
}
