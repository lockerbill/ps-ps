namespace Psps.Core.Jobs;

/// <summary>One job kind's implementation (DS §8.9). Handlers are registered in DI and resolved per job by
/// <see cref="Kind"/>, on a scope of the job's own — so a handler may freely take scoped services
/// (repositories, adapters) and never shares a DbContext with the dispatcher loop.</summary>
public interface IJobHandler
{
    /// <summary>The <c>jobs.kind</c> this handler runs; see <see cref="JobKinds"/>.</summary>
    string Kind { get; }

    /// <summary>Runs — or RESUMES — the job. Read <c>ctx.Checkpoint&lt;T&gt;()</c> to pick up where a previous
    /// attempt stopped, call <c>ctx.CheckpointAsync(state, progress)</c> after every batch of items, and check
    /// <c>ctx.IsCancelRequestedAsync()</c> between items, throwing
    /// <see cref="OperationCanceledException"/> to stop as <c>cancelled</c>. Anything else that escapes marks
    /// the job <c>failed</c> with the exception's message.</summary>
    Task RunAsync(JobContext ctx, CancellationToken ct);
}
