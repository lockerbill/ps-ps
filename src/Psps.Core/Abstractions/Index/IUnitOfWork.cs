namespace Psps.Core.Abstractions.Index;

public interface IUnitOfWork
{
    /// <summary>Runs work inside one transaction (BEGIN IMMEDIATE). Repository writes inside are committed
    /// together; a throw rolls back. Nested calls join the outer transaction.</summary>
    Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);

    Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken ct);
}
