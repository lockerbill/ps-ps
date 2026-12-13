using System.Globalization;

namespace Psps.Core.Paths;

/// <summary>Where the index snapshots live on a partition (DS §8.11): the reserved <c>.psps-index/</c> prefix,
/// relative to the partition root, holding one gzipped copy of the database per run.
///
/// <para>The name carries the instant it was taken, in basic UTC form, so the objects sort by age under a
/// plain listing — which is all a restore has to go on: it reads the prefix with an adapter and no index at
/// all, so the NAME is the only metadata it can trust.</para></summary>
public static class IndexPaths
{
    public const string Prefix = ".psps-index";

    private const string NamePrefix = "psps-index-";

    private const string NameSuffix = ".db.gz";

    private const string InstantFormat = "yyyyMMdd'T'HHmmss'Z'";

    public static ProviderPath PrefixPath => new(Prefix);

    public static string SnapshotName(DateTimeOffset at) =>
        NamePrefix + at.UtcDateTime.ToString(InstantFormat, CultureInfo.InvariantCulture) + NameSuffix;

    public static ProviderPath Snapshot(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return PrefixPath.Combine(name);
    }

    /// <summary>True only for a name <see cref="SnapshotName"/> could have produced — prefix, a REAL instant,
    /// and the suffix. A restore lists a prefix it does not own exclusively, so "looks roughly right" is not
    /// enough: anything else there is somebody else's file.</summary>
    public static bool IsSnapshotName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (!name.StartsWith(NamePrefix, StringComparison.Ordinal) || !name.EndsWith(NameSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var instant = name[NamePrefix.Length..^NameSuffix.Length];
        return DateTimeOffset.TryParseExact(
            instant,
            InstantFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out _);
    }
}
