using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Adapters.OneDrive;

/// <summary>Creates <see cref="IStorageAdapter"/>s over one OneDrive or SharePoint drive (DS §7.4).
///
/// <para>The <see cref="IHttpClientFactory"/> is handed in rather than a client built here: the handler
/// pool has to outlive any one adapter (the registry rebuilds an adapter whenever a partition's
/// <c>updated_at</c> moves), and the named client <see cref="HttpClientName"/> is registered
/// with automatic redirects OFF, which <see cref="OneDriveAdapter.OpenReadAsync"/> depends on.</para>
///
/// <para><b>The drive probe.</b> <see cref="CreateAsync"/> reads the drive document once before building
/// the adapter, because the partition's provider-hash capability follows the DRIVE TYPE — business and
/// document-library drives report <c>quickXorHash</c>, personal ones <c>sha256Hash</c> — and a capability is
/// a promise about every object on the partition (ADR-0016). A config that already names both
/// <c>driveId</c> and <c>driveType</c> has said everything the probe would have learnt, so it is skipped. A
/// probe that fails fails the BUILD: a partition that cannot say which hash it speaks must not reach
/// placement pretending it can.</para></summary>
public sealed partial class OneDriveAdapterFactory(IPspsSettings settings, ILoggerFactory loggers, IHttpClientFactory http)
    : IStorageAdapterFactory
{
    /// <summary>The named <see cref="IHttpClientFactory"/> client this factory asks for. <c>PspsServer</c>
    /// registers it with automatic redirects OFF: Graph answers <c>GET …/content</c> with a <c>302</c> to a
    /// pre-authenticated URL that REFUSES an <c>Authorization</c> header, so the adapter has to see the
    /// redirect and follow it itself (DS §7.4). A host that registers nothing under this name still works —
    /// <see cref="IHttpClientFactory"/> hands back a default client — but its downloads would then be
    /// followed with the bearer token still attached.</summary>
    public const string HttpClientName = "psps.onedrive";

    public string ProviderKind => "onedrive";

    /// <summary><c>clientId</c> is optional because the usual setup has one application registration of the
    /// user's own in <c>providers.onedrive.clientId</c> and many accounts on it. <c>clientSecret</c> is
    /// optional for a different reason: the desktop application ps-ps registers is a PUBLIC client with no
    /// secret at all, authenticating the code exchange with PKCE instead (ADR-0022); a confidential
    /// registration may still supply one. <c>refreshToken</c> is the only thing a partition cannot do
    /// without — it is what the OAuth flow produced and the only credential ps-ps stores.</summary>
    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("clientId", "string", Required: false, Secret: false, Description: "Application (client) id; falls back to providers.onedrive.clientId."),
        new ConfigField("clientSecret", "string", Required: false, Secret: true, Description: "Client secret, for a confidential registration; a public client has none."),
        new ConfigField("refreshToken", "string", Required: true, Secret: true, Description: "Refresh token from the OneDrive OAuth flow."),
        new ConfigField("driveId", "string", Required: false, Secret: false, Description: "Drive to use; default the signed-in user's own."),
        new ConfigField("driveType", "string", Required: false, Secret: false, Description: "personal|business|documentLibrary; probed when absent."),
        new ConfigField("accountEmail", "string", Required: false, Secret: false, Description: "Account the refresh token belongs to; shown in partition listings."),
        new ConfigField("tenant", "string", Required: false, Secret: false, Description: "Entra ID authority; default 'common'."),
    ]);

    /// <summary>A public client authenticating with PKCE (ADR-0022): <see cref="OneDriveOAuthFlow.RequiresClientSecret"/>
    /// is false, so <c>partition add onedrive</c> works with only <c>providers.onedrive.clientId</c>
    /// configured.</summary>
    public IOAuthFlow? OAuth { get; } = new OneDriveOAuthFlow();

    /// <summary>The checks the schema cannot express. Run before an adapter is ever built, so a typo is a
    /// 400 naming the field rather than a 502 from a failed pre-flight.</summary>
    public IReadOnlyList<string> ValidateConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = new List<string>();

        if (TryGetString(config, "driveId", out var driveId) && !DriveId().IsMatch(driveId))
        {
            problems.Add("'driveId' must be a Graph drive id: at least six characters of letters, digits, '!', '.', '_' or '-'.");
        }

        if (TryGetString(config, "driveType", out var driveType)
            && driveType is not ("personal" or "business" or "documentLibrary"))
        {
            problems.Add("'driveType' must be one of personal, business, documentLibrary.");
        }

        if (TryGetString(config, "tenant", out var tenant) && !OneDriveConfig.IsValidTenant(tenant))
        {
            problems.Add("'tenant' is not a valid Entra ID authority (letters, digits, '.' or '-' only).");
        }

        if (!TryGetString(config, "clientId", out _) && string.IsNullOrEmpty(settings.Current.Providers.Onedrive.ClientId))
        {
            problems.Add("'clientId' is required: set it on the partition or as providers.onedrive.clientId.");
        }

        return problems;
    }

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var driveConfig = OneDriveConfig.Parse(config.Config, settings.Current.Providers.Onedrive);
        var root = RootOf(config.Root);

        var client = new OneDriveClient(
            driveConfig,
            http.CreateClient(HttpClientName),
            new SystemClock(),
            OneDriveResilienceOptions.Default.EffectiveAttemptTimeout,
            OneDriveResilienceOptions.Default.EffectiveCompleteAttemptTimeout,
            RotationWriteBack(config),
            timeProvider: null,
            responseWaitTimeout: OneDriveResilienceOptions.Default.EffectiveResponseWaitTimeout);

        try
        {
            var driveType = driveConfig.DriveId is { Length: > 0 } && driveConfig.DriveType is { Length: > 0 }
                ? driveConfig.DriveType
                : await ProbeDriveTypeAsync(client, ct).ConfigureAwait(false);

            return new OneDriveAdapter(
                client,
                root,
                driveType,
                OneDriveLimits.Default,
                OneDriveResilienceOptions.Default,
                loggers.CreateLogger<OneDriveAdapterFactory>());
        }
        catch
        {
            // The adapter never took ownership, so the client (and the access token it holds) is ours to
            // release.
            client.Dispose();
            throw;
        }
    }

    /// <summary>The drive probe, on a pipeline of its own: the adapter that will own one does not exist
    /// yet, and this one call is all it is for. It retries, like <c>GetQuotaAsync</c> and unlike the health
    /// probe — a <c>partition add</c> is a request somebody is waiting on, and a transient <c>503</c> should
    /// be ridden out rather than turned into a failed add.</summary>
    private static async Task<string?> ProbeDriveTypeAsync(OneDriveClient client, CancellationToken ct)
    {
        using var pipeline = new OneDrivePipeline(OneDriveResilienceOptions.Default);
        var drive = await OneDriveAdapter
            .ReadDriveAsync(client, pipeline, "resolve the drive", retry: true, OneDriveResilienceOptions.DefaultMaxErrorBodyBytes, ct)
            .ConfigureAwait(false);

        return drive.DriveType;
    }

    /// <summary>Where a rotated refresh token goes: the registry's write-back into the partition's encrypted
    /// config (ADR-0026), or nowhere when the caller supplied none.</summary>
    private static Func<string, CancellationToken, Task>? RotationWriteBack(PartitionConfig config) =>
        config.PersistSecret is { } persist ? (token, ct) => persist("refreshToken", token, ct) : null;

    /// <summary>The partition's root folder under the drive root. Unlike Drive's, it may be nested — Graph
    /// addresses by path, so <c>team/ps-ps</c> costs nothing extra — but it still has to be a legal provider
    /// path.</summary>
    private static string RootOf(string configured)
    {
        var name = string.IsNullOrEmpty(configured) ? "ps-ps" : configured;

        try
        {
            var parsed = ProviderPath.Parse(name);
            return parsed.IsRoot
                ? throw new StorageException(OneDriveErrors.Provider, "the partition root must name a folder.")
                : parsed.Value;
        }
        catch (Psps.Core.Errors.InvalidPathException ex)
        {
            throw new StorageException(OneDriveErrors.Provider, "the partition root is not a usable folder path.", inner: ex);
        }
    }

    private static bool TryGetString(JsonObject config, string name, out string value)
    {
        if (config.TryGetPropertyValue(name, out var node) && node is not null && node.GetValueKind() == JsonValueKind.String)
        {
            value = node.GetValue<string>();
            return true;
        }

        value = "";
        return false;
    }

    [GeneratedRegex("^[A-Za-z0-9!._-]{6,}$")]
    private static partial Regex DriveId();
}
