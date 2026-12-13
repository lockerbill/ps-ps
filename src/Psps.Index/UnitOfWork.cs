using System.Data;
using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;

namespace Psps.Index;

/// <summary>Groups repository writes into one transaction. A repository write method always calls
/// SaveChangesAsync itself (DS §4); this only wraps those calls in a BEGIN/COMMIT/ROLLBACK so several of
/// them land atomically. Uses <see cref="IsolationLevel.Serializable"/>, which Microsoft.Data.Sqlite maps
/// to `BEGIN IMMEDIATE` (acquiring the write lock up front instead of upgrading a deferred transaction
/// mid-flight, which is what SQLite's single-writer discipline needs). A nested call detects the ambient
/// transaction via <see cref="DatabaseFacade.CurrentTransaction"/> and simply runs the work in it instead
/// of starting a new one.</summary>
internal sealed class UnitOfWork(PspsDbContext db) : IUnitOfWork
{
    public async Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);

        if (db.Database.CurrentTransaction is not null)
        {
            return await work(ct).ConfigureAwait(false);
        }

        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            try
            {
                var result = await work(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                throw;
            }
        }
    }

    public void ResetTracking() => db.ChangeTracker.Clear();

    public async Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);

        await RunInTransactionAsync(
                async innerCt =>
                {
                    await work(innerCt).ConfigureAwait(false);
                    return true;
                },
                ct)
            .ConfigureAwait(false);
    }
}
