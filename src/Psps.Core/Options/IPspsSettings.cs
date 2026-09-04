namespace Psps.Core.Options;

/// <summary>Runtime accessor for the tunable settings (FS §18, DS §12): the effective value of a key is the
/// <c>settings</c>-table override when one exists, otherwise the <see cref="PspsOptions"/> value bound from
/// <c>appsettings.json</c>/environment/defaults. Core reads configuration only through this interface, so it
/// needs no options/DI package reference and services pick up a <c>PATCH /v1/config</c> without being rebuilt.
///
/// <para><see cref="Current"/> is the whole options tree as of *this* read — never cache it across an
/// operation that could span a settings change. The per-section properties are conveniences over it; an
/// implementation only has to supply <see cref="Current"/>.</para></summary>
public interface IPspsSettings
{
    /// <summary>The effective options right now. Re-read it rather than holding on to it.</summary>
    PspsOptions Current { get; }

    ServerOptions Server => Current.Server;

    UploadOptions Upload => Current.Upload;

    PlacementOptions Placement => Current.Placement;

    DedupOptions Dedup => Current.Dedup;

    TrashOptions Trash => Current.Trash;

    HealthOptions Health => Current.Health;

    IntegrityOptions Integrity => Current.Integrity;

    JobsOptions Jobs => Current.Jobs;

    IndexOptions Index => Current.Index;

    ShareOptions Share => Current.Share;

    S3Options S3 => Current.S3;
}
