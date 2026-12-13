using System.Text.Json.Nodes;
using Psps.Adapters.Contract.Fakes;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;

namespace Psps.Server.Tests.Fakes;

/// <summary>A LocalFs partition that pretends to be an OAuth provider: a <see cref="FakeOAuthFlow"/> for
/// <see cref="OAuth"/>, a config schema shaped like a real one (a secret <c>refreshToken</c>, an optional
/// client pair, an <c>accountEmail</c> the exchange fills in) and a real directory underneath — wrapped in a
/// <see cref="FaultyAdapter"/> so any provider call can be made to fail — so a test can drive the whole
/// add/reauth flow (routes, client, CLI, health probe) before any provider SDK exists.
///
/// <para>Registered through <c>PspsFactoryOptions.ConfigureServices</c>. The provider kind is a constructor
/// argument so one test can use a neutral kind (<c>fake</c>, whose client credentials can only come from the
/// request) and another can stand in for <c>gdrive</c> (whose credentials may also come from
/// <c>providers.gdrive.*</c>) — the two branches of the client resolver. The CLI needs the second, because
/// <c>psps partition add gdrive</c> names its provider itself.</para>
///
/// <para><c>path</c> is optional: a CLI <c>partition add</c> for an OAuth provider names no directory, so an
/// omitted one becomes a temp directory named after the partition ID — deterministic, because the registry
/// rebuilds the adapter whenever <c>updated_at</c> moves and a fresh directory each time would lose the
/// partition's content.</para></summary>
public sealed class FakeOAuthAdapterFactory(string providerKind = "fake", bool publicClient = false) : IStorageAdapterFactory
{
    private readonly LocalFsAdapterFactory _inner = new();

    public string ProviderKind { get; } = providerKind;

    /// <summary>The flow this factory hands out, kept typed (rather than through <see cref="OAuth"/>) so a
    /// test can read <see cref="FakeOAuthFlow.LastVerifier"/> after driving <c>oauth/start</c>.</summary>
    public FakeOAuthFlow Flow { get; } = new(providerKind, publicClient);

    /// <summary>Dropbox's own config field names are <c>appKey</c>/<c>appSecret</c>, not the generic
    /// <c>clientId</c>/<c>clientSecret</c> every other provider uses (DS §7.5, <c>DropboxConfig</c>) — a
    /// schema that declared <c>clientId</c>/<c>clientSecret</c> for a <c>dropbox</c>-kind fake would mask a
    /// regression that wrote the wrong field name into the stored config, so the schema is genuinely
    /// per-provider. The names come from <see cref="OAuthClientFields.For"/>, the one alias map Core itself
    /// uses, rather than a hand-kept copy of it.</summary>
    public ConfigSchema ConfigSchema { get; } = BuildSchema(providerKind);

    public IOAuthFlow? OAuth => Flow;

    private static ConfigSchema BuildSchema(string providerKind)
    {
        var (idField, secretField) = OAuthClientFields.For(providerKind);

        var fields = new List<ConfigField>
        {
            new("refreshToken", "string", Required: true, Secret: true, Description: "OAuth refresh token."),
            new("accountEmail", "string", Required: false, Secret: false, Description: "The account the grant belongs to."),
            new(idField, "string", Required: false, Secret: false, Description: "OAuth client id; falls back to the server-wide one."),
            new(secretField, "string", Required: false, Secret: true, Description: "OAuth client secret; falls back to the server-wide one."),
            new("path", "string", Required: false, Secret: false, Description: "Test-only: the directory standing in for the account."),
            new ConfigField("capacityBytes", "integer", Required: false, Secret: false),
        };

        // driveId/tenant are OneDrive-only concepts (Task 6); Dropbox has neither, and a schema that declared
        // them anyway would let a stray write of either through undetected.
        if (providerKind != "dropbox")
        {
            fields.Add(new ConfigField("driveId", "string", Required: false, Secret: false, Description: "Test-only: stands in for a OneDrive/SharePoint driveId, unused by the backing adapter."));
            fields.Add(new ConfigField("tenant", "string", Required: false, Secret: false, Description: "Test-only: stands in for a OneDrive tenant, unused by the backing adapter."));
        }

        return new ConfigSchema(fields);
    }

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var backing = config.Config;
        if (!backing.ContainsKey("path"))
        {
            var directory = Path.Combine(Path.GetTempPath(), "psps-tests", ProviderKind, config.PartitionId);
            Directory.CreateDirectory(directory);
            backing = new JsonObject { ["path"] = directory };
        }

        var adapter = await _inner.CreateAsync(config with { Config = backing }, ct).ConfigureAwait(false);

        // Wrapped like localfs-faulty is, and behaviourally identical until a test asks for trouble through
        // FaultyAdapterControl.For(<partition name>) — which is how a provider call made AFTER a successful
        // code exchange (the add-time health probe) can be made to fail.
        return new FaultyAdapter(adapter, FaultyAdapterControl.For(config.Name));
    }
}
