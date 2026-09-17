using System.Text.Json;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Time;

namespace Psps.Core.Jobs;

/// <summary>What a handler sees of its own job (DS §8.9): its parameters, its checkpoint, and the two writes
/// it is allowed to make — progress and checkpoint. Status, timestamps and <c>error</c> belong to
/// <see cref="JobDispatcher"/>; a handler never sets them.
///
/// <para><see cref="Job"/> is the live row object the dispatcher will write when the handler returns, so a
/// checkpoint taken here is already reflected in the final <c>succeeded</c>/<c>failed</c> write.</para></summary>
public sealed class JobContext(Job job, IJobRepository jobs, IClock clock)
{
    public Job Job { get; } = job;

    /// <summary>The clock the job should date its work by — never <see cref="DateTimeOffset.UtcNow"/>
    /// directly, so a test can drive a retention or expiry job to a fixed instant.</summary>
    public DateTimeOffset Now => clock.UtcNow;

    /// <summary>What <see cref="SetResult{T}"/> serialised, or null when the handler set nothing. The
    /// dispatcher writes it to <c>jobs.result_json</c> in the same conditional write that marks the job
    /// succeeded, so a result is only ever published by a job that finished.</summary>
    public string? ResultJson { get; private set; }

    /// <summary><c>params_json</c> as <typeparamref name="T"/>.</summary>
    public T? Params<T>() => Deserialize<T>(Job.ParamsJson);

    /// <summary>The handler's REPORT — a rescan's counts, a drain's totals, a snapshot's name (DS §8.9).
    /// Recorded when the handler RETURNS, so a handler may revise it as it goes and a handler that throws
    /// publishes nothing. Same serializer settings as <c>params_json</c>, which is what keeps the two halves
    /// of a job row readable the same way.</summary>
    public void SetResult<T>(T result) => ResultJson = JsonSerializer.Serialize(result);

    /// <summary><c>checkpoint_json</c> as <typeparamref name="T"/>, or <c>default</c> for a job that has never
    /// checkpointed — i.e. "start from the beginning".</summary>
    public T? Checkpoint<T>() => Job.CheckpointJson is null ? default : Deserialize<T>(Job.CheckpointJson);

    /// <summary>Records resume state and progress in ONE row write, so a crash can never leave a job claiming
    /// progress it cannot resume from.
    ///
    /// <para>A NARROW write of the two columns a handler owns, never the whole row: <c>cancel_requested</c>
    /// is set from another scope while the handler works, and writing this snapshot back would clear it. The
    /// pre-checkpoint <see cref="IsCancelRequestedAsync"/> poll handlers take is still worth having — it
    /// stops the work early — but it cannot close the window on its own, and this is what makes the window
    /// harmless.</para></summary>
    public Task CheckpointAsync<T>(T state, JobProgress progress, CancellationToken ct)
    {
        Job.CheckpointJson = JsonSerializer.Serialize(state);
        Job.ProgressJson = JsonSerializer.Serialize(progress);
        return jobs.UpdateProgressAsync(Job.Id, Job.ProgressJson, Job.CheckpointJson, ct);
    }

    /// <summary>Progress only — for a job whose resume point has not moved (a long single item, say). The
    /// resume state goes out unchanged, so this is the same narrow write.</summary>
    public Task ProgressAsync(JobProgress progress, CancellationToken ct)
    {
        Job.ProgressJson = JsonSerializer.Serialize(progress);
        return jobs.UpdateProgressAsync(Job.Id, Job.ProgressJson, Job.CheckpointJson, ct);
    }

    /// <summary>Re-reads the row: cancellation is a flag another request set, not something the in-memory copy
    /// can know about. Call it between items, not inside one.</summary>
    public async Task<bool> IsCancelRequestedAsync(CancellationToken ct)
    {
        var fresh = await jobs.GetByIdAsync(Job.Id, ct).ConfigureAwait(false);
        if (fresh?.CancelRequested != true)
        {
            return false;
        }

        Job.CancelRequested = true;
        return true;
    }

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
