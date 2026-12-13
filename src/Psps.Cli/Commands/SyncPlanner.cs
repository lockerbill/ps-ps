namespace Psps.Cli.Commands;

/// <summary>What <see cref="SyncPlanner"/> decided about one source file (FS §17).</summary>
public enum SyncDecision
{
    /// <summary>The destination has no such file, or one whose size differs: copy it.</summary>
    Transfer,

    /// <summary>Same size and same mtime (to the second): assume identical, copy nothing.</summary>
    Skip,

    /// <summary>Same size but a different mtime: the caller must compare content hashes before deciding
    /// (equal → skip, different → transfer). Kept out of the planner because it needs I/O.</summary>
    CompareHash,
}

/// <summary>One file on either side of a sync, addressed by its path relative to the root being synced
/// (always <c>/</c>-separated). <paramref name="Sha256"/> is filled in only where it is already known — a
/// remote node carries it in its listing, a local file does not.</summary>
public sealed record SyncEntry(string RelativePath, long Size, DateTimeOffset Mtime, string? Sha256);

/// <summary>One source file and the destination entry it was compared against (null when there is none).</summary>
public sealed record SyncPlanItem(SyncEntry Source, SyncEntry? Destination, SyncDecision Decision);

/// <summary>The whole one-way diff: what to do with each source file, plus the destination files that have no
/// source counterpart (only populated when <c>--delete</c> was asked for).</summary>
public sealed record SyncPlan(IReadOnlyList<SyncPlanItem> Items, IReadOnlyList<SyncEntry> Deletions);

/// <summary>The one-way diff behind <c>psps sync</c> (FS §17), kept free of HTTP and the filesystem so it can
/// be tested on its own: size first, then mtime at second precision (the finest resolution every provider and
/// the index agree on), and only when those disagree does the caller pay for a hash comparison.</summary>
public static class SyncPlanner
{
    public static SyncDecision Decide(SyncEntry source, SyncEntry? destination)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (destination is null || destination.Size != source.Size)
        {
            return SyncDecision.Transfer;
        }

        return SameSecond(source.Mtime, destination.Mtime) ? SyncDecision.Skip : SyncDecision.CompareHash;
    }

    /// <summary>Pairs every source entry with its destination counterpart by relative path, in ordinal path
    /// order so a run's output is stable. <paramref name="delete"/> false leaves
    /// <see cref="SyncPlan.Deletions"/> empty — extra files at the destination are simply left alone.</summary>
    public static SyncPlan Create(IEnumerable<SyncEntry> source, IEnumerable<SyncEntry> destination, bool delete)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var destinationByPath = destination.ToDictionary(e => e.RelativePath, StringComparer.Ordinal);

        var items = source
            .OrderBy(e => e.RelativePath, StringComparer.Ordinal)
            .Select(e =>
            {
                var match = destinationByPath.GetValueOrDefault(e.RelativePath);
                return new SyncPlanItem(e, match, Decide(e, match));
            })
            .ToList();

        if (!delete)
        {
            return new SyncPlan(items, []);
        }

        var sourcePaths = items.Select(i => i.Source.RelativePath).ToHashSet(StringComparer.Ordinal);
        var deletions = destinationByPath.Values
            .Where(e => !sourcePaths.Contains(e.RelativePath))
            .OrderBy(e => e.RelativePath, StringComparer.Ordinal)
            .ToList();

        return new SyncPlan(items, deletions);
    }

    /// <summary>FS §17 compares mtimes at second precision: an NTFS tick, a unix-ms timestamp and a provider's
    /// own metadata never agree below that, and treating that noise as a change would re-transfer every file.</summary>
    public static bool SameSecond(DateTimeOffset left, DateTimeOffset right) =>
        left.ToUnixTimeSeconds() == right.ToUnixTimeSeconds();
}
