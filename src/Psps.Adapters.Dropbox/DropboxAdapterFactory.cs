using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Adapters.Dropbox;

/// <summary>Creates <see cref="IStorageAdapter"/>s over one Dropbox account (DS §7.5).
///
/// <para>The <see cref="IHttpClientFactory"/> is handed in rather than a client built here: the handler pool
/// has to outlive any one adapter (the registry rebuilds an adapter whenever a partition's
/// <c>updated_at</c> moves). <c>PspsServer</c> registers the named client <see cref="HttpClientName"/> with
/// automatic redirects off — Dropbox serves every body itself, so a redirect is never expected, and one that
/// did arrive must not be followed with the bearer token attached.</para>
///
/// <para>Unlike OneDrive's there is no probe: every Dropbox account speaks the same content hash, so there is
/// nothing to learn before the adapter exists, and building one costs no request at all.</para></summary>
public sealed class DropboxAdapterFactory(IPspsSettings settings, ILoggerFactory loggers, IHttpClientFactory http)
    : IStorageAdapterFactory
{
    /// <summary>The named <see cref="IHttpClientFactory"/> client this factory asks for.</summary>
    public const string HttpClientName = "psps.dropbox";

    private const string Kind = "dropbox";

    /// <summary>Where this provider's OAuth client id and secret are stored (<c>appKey</c>/<c>appSecret</c>):
    /// named once, in <see cref="OAuthClientFields"/>, which the reauth path reads back with too.</summary>
    private static readonly (string IdField, string SecretField) Client = OAuthClientFields.For(Kind);

    public string ProviderKind => Kind;

    /// <summary><c>appKey</c> is optional because the usual setup has one scoped app of the user's own in
    /// <c>providers.dropbox.appKey</c> and many accounts on it. <c>appSecret</c> is optional because ps-ps
    /// authorises with PKCE and a desktop install never holds the app's secret (ADR-0022); an app set up as a
    /// confidential client may still supply one. <c>refreshToken</c> is the one thing a partition cannot do
    /// without.</summary>
    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField(Client.IdField, "string", Required: false, Secret: false, Description: "Dropbox app key; falls back to providers.dropbox.appKey."),
        new ConfigField(Client.SecretField, "string", Required: false, Secret: true, Description: "App secret, for a confidential app; a PKCE install has none."),
        new ConfigField("refreshToken", "string", Required: true, Secret: true, Description: "Refresh token from the Dropbox OAuth flow."),
        new ConfigField("accountEmail", "string", Required: false, Secret: false, Description: "Account the refresh token belongs to; shown in partition listings."),
    ]);

    /// <summary>A public client authenticating with PKCE (ADR-0022): <see cref="DropboxOAuthFlow.RequiresClientSecret"/>
    /// is false, so <c>partition add dropbox</c> works with only <c>providers.dropbox.appKey</c>
    /// configured.</summary>
    public IOAuthFlow? OAuth { get; } = new DropboxOAuthFlow();

    public IReadOnlyList<string> ValidateConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = new List<string>();

        if (!HasString(config, Client.IdField) && string.IsNullOrEmpty(settings.Current.Providers.Dropbox.AppKey))
        {
            problems.Add($"'{Client.IdField}' is required: set it on the partition or as providers.dropbox.appKey.");
        }

        return problems;
    }

    public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var dropboxConfig = DropboxConfig.Parse(config.Config, settings.Current.Providers.Dropbox);
        var root = RootOf(config.Root);

        var client = new DropboxClient(
            dropboxConfig,
            http.CreateClient(HttpClientName),
            new SystemClock(),
            DropboxResilienceOptions.Default.EffectiveAttemptTimeout,
            DropboxResilienceOptions.Default.EffectiveCompleteAttemptTimeout,
            config.WriteBackOf("refreshToken"),
            timeProvider: null,
            responseWaitTimeout: DropboxResilienceOptions.Default.EffectiveResponseWaitTimeout);

        return Task.FromResult<IStorageAdapter>(new DropboxAdapter(
            client,
            root,
            DropboxLimits.Default,
            DropboxResilienceOptions.Default,
            loggers.CreateLogger<DropboxAdapterFactory>()));
    }

    /// <summary>The partition's root folder, relative to the account root. It may be nested
    /// (<c>team/ps-ps</c>) but must be a legal provider path AND a name Dropbox would accept — refused here,
    /// at build time, rather than on every operation.</summary>
    private static string RootOf(string configured)
    {
        ProviderPath parsed;
        try
        {
            parsed = ProviderPath.Parse(string.IsNullOrEmpty(configured) ? "ps-ps" : configured);
        }
        catch (Psps.Core.Errors.InvalidPathException ex)
        {
            throw new StorageException(DropboxErrors.Provider, "the partition root is not a usable folder path.", inner: ex);
        }

        if (parsed.IsRoot)
        {
            parsed = new ProviderPath("ps-ps");
        }

        // Throws, naming the rule, for a segment Dropbox would refuse.
        DropboxPaths.ToApiPath(parsed);
        return parsed.Value;
    }

    private static bool HasString(JsonObject config, string name) =>
        config.TryGetPropertyValue(name, out var node)
        && node is not null
        && node.GetValueKind() == JsonValueKind.String
        && node.GetValue<string>().Length > 0;
}
