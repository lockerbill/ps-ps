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
    /// <c>await ctx.IsCancelRequestedAsync(ct)</c> between items, throwing
    /// <see cref="OperationCanceledException"/> to stop as <c>cancelled</c>.
    ///
    /// <para><paramref name="ct"/> is the HOST's shutdown token, not the cancel flag: a job stopped by it is
    /// left <c>running</c> and resumed after the restart, whereas one stopped because
    /// <c>IsCancelRequestedAsync</c> said so ends <c>cancelled</c>. Any other exception — including an
    /// <see cref="OperationCanceledException"/> from some token of the handler's own — marks the job
    /// <c>failed</c> with that exception's message.</para></summary>
    Task RunAsync(JobContext ctx, CancellationToken ct);
}
