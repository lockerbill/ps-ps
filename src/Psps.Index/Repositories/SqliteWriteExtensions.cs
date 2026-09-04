using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Psps.Core.Errors;

namespace Psps.Index.Repositories;

/// <summary>SaveChangesAsync wrapper that maps a UNIQUE constraint violation (SQLite primary result code
/// 19 = SQLITE_CONSTRAINT, extended code 2067 = SQLITE_CONSTRAINT_UNIQUE or 1555 = SQLITE_CONSTRAINT_PRIMARYKEY)
/// to <see cref="AlreadyExistsException"/>. Other constraint violations (e.g. foreign keys) are left to
/// propagate as-is.</summary>
internal static class SqliteWriteExtensions
{
    public static async Task SaveChangesMappingUniqueViolationAsync(this DbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            throw new AlreadyExistsException(ex.InnerException!.Message);
        }
    }

    /// <summary>Detaches any entity of the same type and key that the context is ALREADY tracking as a
    /// different object, so <c>DbSet.Update</c> can attach <paramref name="entity"/> instead of throwing an
    /// identity conflict. Repositories hand out <c>AsNoTracking</c> snapshots, so one operation can legitimately
    /// hold two snapshots of the same row — a dedup reference removal promoting a node another service loaded
    /// earlier, say — and the caller's is the one that must win.</summary>
    public static void DetachConflicting<TEntity>(this DbContext db, TEntity entity, Func<TEntity, TEntity, bool> sameKey)
        where TEntity : class
    {
        foreach (var tracked in db.ChangeTracker.Entries<TEntity>().ToList())
        {
            if (!ReferenceEquals(tracked.Entity, entity) && sameKey(tracked.Entity, entity))
            {
                tracked.State = EntityState.Detached;
            }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteErrorCode: 19 } sqliteEx
        && sqliteEx.SqliteExtendedErrorCode is 2067 or 1555;
}
