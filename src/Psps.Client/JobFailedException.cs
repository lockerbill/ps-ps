namespace Psps.Client;

/// <summary>A job the caller waited on ended <c>failed</c> or <c>cancelled</c>. <see cref="Job"/> is the
/// terminal row, so a caller can report the server's own <c>error</c> text rather than a guess.</summary>
public sealed class JobFailedException : Exception
{
    public JobFailedException(JobModel job)
        : base(Describe(job)) => Job = job;

    public JobModel Job { get; }

    private static string Describe(JobModel job)
    {
        ArgumentNullException.ThrowIfNull(job);

        var detail = string.IsNullOrEmpty(job.Error) ? "" : $": {job.Error}";
        return $"Job {job.Id} ({job.Kind}) {job.Status}{detail}";
    }
}
