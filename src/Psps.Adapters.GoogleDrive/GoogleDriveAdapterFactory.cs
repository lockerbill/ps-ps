using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Creates <see cref="IStorageAdapter"/>s over a Google Drive account (DS §7.3).
///
/// <para>The rate limiters are handed in rather than created here: Drive's quota is per user and shared by
/// every partition that uses the same OAuth client, so the bucket has to outlive any one adapter. The
/// registry is a process singleton (<c>PspsServer</c>) and this factory only ever looks a bucket up by
/// client id.</para></summary>
public sealed partial class GoogleDriveAdapterFactory(IPspsSettings settings, ILoggerFactory loggers, GoogleDriveRateLimiters limiters) : IStorageAdapterFactory
{
    public string ProviderKind => "gdrive";

    /// <summary><c>clientId</c>/<c>clientSecret</c> are optional because the usual setup has one OAuth
    /// client of the user's own in <c>providers.gdrive.*</c> and many accounts on it; a partition may still
    /// override both. <c>refreshToken</c> is the only thing a partition cannot do without — it is what the
    /// OAuth flow produced and the only credential ps-ps stores.</summary>
    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("clientId", "string", Required: false, Secret: false, Description: "OAuth client id; falls back to providers.gdrive.clientId."),
        new ConfigField("clientSecret", "string", Required: false, Secret: true, Description: "OAuth client secret; falls back to providers.gdrive.clientSecret."),
        new ConfigField("refreshToken", "string", Required: true, Secret: true, Description: "Refresh token from the Drive OAuth flow."),
        new ConfigField("rootFolderId", "string", Required: false, Secret: false, Description: "Folder the partition root is created under; default My Drive."),
        new ConfigField("accountEmail", "string", Required: false, Secret: false, Description: "Account the refresh token belongs to; shown in partition listings."),
    ]);

    /// <summary>The flow is stateless, so one instance serves every partition on this provider
    /// (<see cref="IOAuthFlow"/>).</summary>
    public IOAuthFlow? OAuth { get; } = new GoogleDriveOAuthFlow();

    /// <summary>The checks the schema cannot express. Run before an adapter is ever built, so a typo is a
    /// 400 naming the field rather than a 502 from a failed pre-flight.</summary>
    public IReadOnlyList<string> ValidateConfig(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var problems = new List<string>();

        if (TryGetString(config, "rootFolderId", out var rootFolderId) && !FolderId().IsMatch(rootFolderId))
        {
            problems.Add("'rootFolderId' must be a Drive folder id: at least 10 characters of letters, digits, '-' or '_'.");
        }

        var gdrive = settings.Current.Providers.Gdrive;

        if (!TryGetString(config, "clientId", out _) && string.IsNullOrEmpty(gdrive.ClientId))
        {
            problems.Add("'clientId' is required: set it on the partition or as providers.gdrive.clientId.");
        }

        if (!TryGetString(config, "clientSecret", out _) && string.IsNullOrEmpty(gdrive.ClientSecret))
        {
            problems.Add("'clientSecret' is required: set it on the partition or as providers.gdrive.clientSecret.");
        }

        return problems;
    }

    public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        var driveConfig = GoogleDriveConfig.Parse(config.Config, settings.Current.Providers.Gdrive);

        // A root stored as "ps-ps/" or "/ps-ps" is the same folder: Drive names are single segments, and a
        // slash in one would be part of the name rather than a separator.
        var rootName = (string.IsNullOrEmpty(config.Root) ? "ps-ps" : config.Root).Trim('/');
        if (rootName.Length == 0 || rootName.Contains('/', StringComparison.Ordinal))
        {
            throw new StorageException(ProviderKind, "the partition root must be a single folder name.");
        }

        IStorageAdapter adapter = new GoogleDriveAdapter(
            new GoogleDriveClient(driveConfig),
            rootName,
            driveConfig.RootFolderId,
            GoogleDriveLimits.Default,
            GoogleDriveResilienceOptions.Default,
            limiters.Get(driveConfig.ClientId),
            loggers.CreateLogger<GoogleDriveAdapterFactory>());

        return Task.FromResult(adapter);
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

    [GeneratedRegex("^[A-Za-z0-9_-]{10,}$")]
    private static partial Regex FolderId();
}
