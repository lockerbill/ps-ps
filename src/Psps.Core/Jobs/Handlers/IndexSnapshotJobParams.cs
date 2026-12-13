using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary>Where a snapshot got to, written after every partition it finishes (DS §8.9).
///
/// <para><paramref name="Name"/> pins the object name for the whole run, so a job resumed after a crash
/// carries on filling in the copy the finished partitions already hold instead of leaving two different
/// databases sharing one name — which a restore, picking by name alone, could not tell apart. If the local
/// working copy is gone the run starts over under a fresh name for exactly that reason.</para></summary>
public sealed record IndexSnapshotCheckpoint(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("donePartitionIds")] IReadOnlyList<string> DonePartitionIds);

/// <summary>What the snapshot did, published as the job's <c>result</c> (FS §16): the NAME is the thing an
/// operator needs — it is what <c>psps index restore --snapshot</c> takes — and
/// <paramref name="PartitionIds"/> names only the partitions that really accepted a copy.
/// <paramref name="Deleted"/> is how many older copies the retention sweep removed (FS §7).</summary>
public sealed record IndexSnapshotResult(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("partitionIds")] IReadOnlyList<string> PartitionIds,
    [property: JsonPropertyName("deleted")] int Deleted);
