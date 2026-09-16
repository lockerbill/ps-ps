namespace Psps.Core.Domain;

/// <summary>DS §3.2 "index_snapshots" entity. Plain class used directly as an EF entity by Psps.Index.
///
/// <para>One row per copy of the index left on a partition (DS §8.11): the snapshot job gzips the database
/// and puts it at <c>.psps-index/&lt;name&gt;</c> on each target, and these rows are what the listing and the
/// retention sweep read. The row is only a record of a backup — deleting the partition takes its rows with
/// it.</para></summary>
public sealed class IndexSnapshot
{
    public required string Id { get; set; }

    public required string PartitionId { get; set; }

    /// <summary>The object's file name, <c>psps-index-&lt;yyyyMMddTHHmmssZ&gt;.db.gz</c>
    /// (<c>Psps.Core.Paths.IndexPaths</c>). The same snapshot carries the same name on every partition it was
    /// written to, which is what lets a restore ask for one by name.</summary>
    public required string Name { get; set; }

    /// <summary>Adapter-specific JSON: how to read the object back.</summary>
    public required string ProviderRef { get; set; }

    public long Size { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
