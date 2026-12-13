using Psps.Core.Jobs;

namespace Psps.Core.Tests.Fakes;

/// <summary>An <see cref="IJobHandler"/> whose body a test supplies. Also counts its runs, so a test can tell
/// "resumed once" from "ran twice".</summary>
public sealed class FakeJobHandler(string kind, Func<JobContext, CancellationToken, Task> run) : IJobHandler
{
    private int _runs;

    public string Kind { get; } = kind;

    /// <summary>How many times <see cref="RunAsync"/> has been entered.</summary>
    public int Runs => Volatile.Read(ref _runs);

    public Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        Interlocked.Increment(ref _runs);
        return run(ctx, ct);
    }
}
