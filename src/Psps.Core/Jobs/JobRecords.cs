using Psps.Core.Paths;

namespace Psps.Core.Jobs;

/// <summary><c>jobs.progress_json</c> (FS §16). Counts are whatever the handler's unit of work is — files for
/// a folder job, blobs for a scrub; <see cref="CurrentItem"/> is free text for the UI and MUST NOT be used to
/// drive any decision.</summary>
public sealed record JobProgress(long Done, long Total, long BytesDone, long BytesTotal, string? CurrentItem);

/// <summary>What <see cref="JobService.EnqueueAsync"/> needs to create a job row.
///
/// <para><paramref name="PartitionIds"/> are the partitions the job performs I/O against — the runner will not
/// start a job whose partitions overlap a running job's (DS §8.9). An empty list means "no partition I/O", and
/// such a job is never held back for that reason. <paramref name="LockedPrefixes"/> are the virtual paths the
/// write path refuses to write at, under, or above while the job is queued or running (FS §3.3).
/// <paramref name="Singleton"/> means at most one job of this kind may be queued or running at a time.</para></summary>
public sealed record EnqueueJob(
    string Kind,
    object Params,
    IReadOnlyList<string> PartitionIds,
    IReadOnlyList<VirtualPath> LockedPrefixes,
    bool Singleton = false);
