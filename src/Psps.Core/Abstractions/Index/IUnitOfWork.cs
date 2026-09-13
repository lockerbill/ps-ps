namespace Psps.Core.Abstractions.Index;

public interface IUnitOfWork
{
    /// <summary>Runs work inside one transaction (BEGIN IMMEDIATE). Repository writes inside are committed
    /// together; a throw rolls back. Nested calls join the outer transaction.</summary>
    Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);

    Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken ct);

    /// <summary>Forgets every entity this unit of work is still tracking. Nothing is written and nothing is
    /// rolled back — the repositories persist on every call — so this is safe to call between items and
    /// never inside a transaction.
    ///
    /// <para>It exists for the long-running jobs. A job gets ONE scope, and therefore one context, for its
    /// whole run; an update leaves its entity tracked, so an untouched tracker grows by one entity per file
    /// and every later write then scans all of them (identity resolution, change detection). Per-item cost
    /// grows with how far in the job is and the total goes quadratic. A handler calls this at each
    /// checkpoint, which is the one moment it holds nothing it still needs.</para></summary>
    void ResetTracking();
}
