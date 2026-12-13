namespace Psps.Core.Jobs;

/// <summary>The wake-up the runner loop sleeps on (DS §8.9). <see cref="JobService.EnqueueAsync"/> raises it so
/// a job enqueued in-process starts now rather than at the next poll; the loop still polls on a timeout, so a
/// missed signal only ever costs latency, never correctness.
///
/// <para>A process-wide singleton, and deliberately not a queue: it carries no payload and coalesces, because
/// "something changed, look again" is all the dispatcher needs to know.</para></summary>
public sealed class JobSignal
{
    private readonly SemaphoreSlim _gate = new(0, 1);

    public void Raise()
    {
        try
        {
            _gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already raised and not yet observed: coalesced on purpose.
        }
    }

    /// <summary>Completes as soon as <see cref="Raise"/> is called, or after <paramref name="timeout"/>,
    /// whichever comes first. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> fires.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct) =>
        await _gate.WaitAsync(timeout, ct).ConfigureAwait(false);
}
