namespace Psps.Core.Options;

/// <summary>Root configuration (FS §18), bound from environment (<c>PSPS_</c> prefix, <c>__</c> nesting),
/// <c>appsettings.json</c> in the data directory, then defaults.</summary>
public sealed class PspsOptions
{
    public string DataDir { get; set; } = "/data";

    public ServerOptions Server { get; set; } = new();

    public UploadOptions Upload { get; set; } = new();

    public PlacementOptions Placement { get; set; } = new();

    public DedupOptions Dedup { get; set; } = new();

    public TrashOptions Trash { get; set; } = new();

    public HealthOptions Health { get; set; } = new();

    public IntegrityOptions Integrity { get; set; } = new();

    public JobsOptions Jobs { get; set; } = new();

    public IndexOptions Index { get; set; } = new();

    public ShareOptions Share { get; set; } = new();

    public S3Options S3 { get; set; } = new();

    public MetricsOptions Metrics { get; set; } = new();

    public ProvidersOptions Providers { get; set; } = new();
}

public sealed class ServerOptions
{
    public string Listen { get; set; } = "http://0.0.0.0:8080";

    public bool AllowInsecure { get; set; }

    /// <summary>Required in production: used in share URLs and OAuth redirect URIs.</summary>
    public string? PublicUrl { get; set; }

    public List<string> TrustedProxies { get; set; } = [];
}

public sealed class UploadOptions
{
    /// <summary>REST resumable part size.</summary>
    public long PartSize { get; set; } = 32L * 1024 * 1024;

    /// <summary>CLI threshold.</summary>
    public long SingleShotMaxBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>Disk budget for out-of-order parts.</summary>
    public long PartBufferBytes { get; set; } = 1024L * 1024 * 1024;

    public TimeSpan SessionTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Cron expression for the <c>upload-cleanup</c> job (DS §8.9): every ten minutes by default,
    /// because an expired session holds both a reservation and a provider temporary.</summary>
    public string CleanupSchedule { get; set; } = "*/10 * * * *";
}

public sealed class PlacementOptions
{
    public double DefaultHeadroomPercent { get; set; } = 2;

    public long DefaultHeadroomBytes { get; set; } = 512L * 1024 * 1024;
}

public sealed class DedupOptions
{
    /// <summary>"reference" | "off".</summary>
    public string Mode { get; set; } = "reference";
}

public sealed class TrashOptions
{
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Cron expression for the <c>trash-purge</c> job (DS §8.9): 04:00 daily by default, out of the
    /// way of the 03:00 index snapshot.</summary>
    public string PurgeSchedule { get; set; } = "0 4 * * *";
}

public sealed class HealthOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
}

public sealed class IntegrityOptions
{
    /// <summary>Cron expression.</summary>
    public string MetadataScrubSchedule { get; set; } = "0 3 * * 0";

    /// <summary>Cron expression for the sampled full scrub.</summary>
    public string FullScrubSchedule { get; set; } = "0 4 * * 0";

    public double FullScrubSamplePercent { get; set; } = 2;
}

public sealed class JobsOptions
{
    /// <summary>Global running-job cap.</summary>
    public int MaxConcurrent { get; set; } = 4;

    /// <summary>0 = unlimited.</summary>
    public long MaxBytesPerSecond { get; set; }
}

public sealed class IndexOptions
{
    /// <summary>Daily 03:00 by default.</summary>
    public string SnapshotSchedule { get; set; } = "0 3 * * *";

    public int SnapshotsToKeep { get; set; } = 14;
}

public sealed class ShareOptions
{
    /// <summary>Per IP.</summary>
    public int RateLimitPerMinute { get; set; } = 60;

    /// <summary>Per token (DESIGN §9.4). Configurable so the password lockout stays reachable: it trips on
    /// the tenth failure, which at the default of ten requests a minute is the last request the window
    /// allows, so its own 429 would otherwise only ever be seen in the NEXT minute.</summary>
    public int TokenRateLimitPerMinute { get; set; } = 10;
}

public sealed class S3Options
{
    /// <summary>e.g. "s3.example.com" to enable "bucket.s3.example.com"; unset disables virtual-hosted style.</summary>
    public string? VirtualHostBase { get; set; }
}

public sealed class MetricsOptions
{
    /// <summary><c>metrics.allowAnonymous</c> (FS §18, ADR-0028): false (default) means <c>GET /metrics</c>
    /// needs an API key of at least <c>ro</c> scope, because partition names and sizes are operator data.
    /// Start-time only — it is not in the runtime-tunable settings catalog.</summary>
    public bool AllowAnonymous { get; set; }
}

public sealed class ProvidersOptions
{
    public GdriveOptions Gdrive { get; set; } = new();

    public OnedriveOptions Onedrive { get; set; } = new();

    public DropboxOptions Dropbox { get; set; } = new();
}

public sealed class GdriveOptions
{
    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }
}

public sealed class OnedriveOptions
{
    public string? ClientId { get; set; }
}

public sealed class DropboxOptions
{
    public string? AppKey { get; set; }
}
