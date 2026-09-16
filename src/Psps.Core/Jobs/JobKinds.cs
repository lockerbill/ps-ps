namespace Psps.Core.Jobs;

/// <summary>The <c>jobs.kind</c> values (FS §16). The constants exist for every kind the spec names, including
/// the ones no handler implements yet, so a scheduler or an API filter can reference them by name rather than
/// by literal.</summary>
public static class JobKinds
{
    public const string FolderMove = "folder-move";
    public const string FolderCopy = "folder-copy";
    public const string FolderDelete = "folder-delete";
    public const string TrashPurge = "trash-purge";
    public const string UploadCleanup = "upload-cleanup";
    public const string Migrate = "migrate";
    public const string Drain = "drain";
    public const string Rebalance = "rebalance";
    public const string Scrub = "scrub";
    public const string IndexSnapshot = "index-snapshot";
    public const string Rescan = "rescan";
    public const string HealthCheck = "health-check";

    /// <summary>The kinds of which at most one may be queued or running at a time (FS §16 for
    /// <see cref="Drain"/>/<see cref="Rebalance"/>; contracts.md "Jobs" adds the housekeeping sweeps, where a
    /// second concurrent run would only fight the first for the same rows — which is equally true of a second
    /// <see cref="Scrub"/> over the same blobs or a second <see cref="IndexSnapshot"/> of the same index).</summary>
    public static IReadOnlySet<string> Singletons { get; } =
        new HashSet<string>(StringComparer.Ordinal) { TrashPurge, UploadCleanup, Drain, Rebalance, Scrub, IndexSnapshot };
}
