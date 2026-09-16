namespace Psps.Core.Domain;

/// <summary>DS §3.2 "jobs" entity. Plain class used directly as an EF entity by Psps.Index. M2 adds the
/// table and this domain class only — no runner, no endpoints (those arrive in M6).</summary>
public sealed class Job
{
    public required string Id { get; set; }

    public required string Kind { get; set; }

    /// <summary>"queued" | "running" | "succeeded" | "failed" | "cancelled".</summary>
    public required string Status { get; set; }

    public required string ParamsJson { get; set; }

    public string? ProgressJson { get; set; }

    public string? CheckpointJson { get; set; }

    public string? Error { get; set; }

    /// <summary>The report a succeeded handler left behind (<c>JobContext.SetResult</c>), serialised — a
    /// rescan's counts, a drain's totals, a snapshot's name. Null until the job succeeds, and null forever for
    /// a job that failed or was cancelled. Surfaced by the API as <c>result</c>.</summary>
    public string? ResultJson { get; set; }

    /// <summary>JSON array: partitions the job performs I/O against; used for per-partition exclusivity.</summary>
    public required string PartitionIdsJson { get; set; }

    /// <summary>JSON array: virtual path prefixes under which writes are refused with `JobConflict` while
    /// the job is queued or running.</summary>
    public required string LockedPrefixesJson { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool CancelRequested { get; set; }
}
