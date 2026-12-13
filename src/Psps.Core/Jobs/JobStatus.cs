namespace Psps.Core.Jobs;

/// <summary>The <c>jobs.status</c> values (FS §16). <see cref="Queued"/> and <see cref="Running"/> are the two
/// "active" states: they are what holds a path lock, keeps a partition busy and keeps a <c>job</c> reservation
/// alive.</summary>
public static class JobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>True for <see cref="Queued"/> and <see cref="Running"/>.</summary>
    public static bool IsActive(string status) =>
        string.Equals(status, Queued, StringComparison.Ordinal) || string.Equals(status, Running, StringComparison.Ordinal);

    /// <summary>True once the job can no longer change state on its own.</summary>
    public static bool IsTerminal(string status) => !IsActive(status);
}
