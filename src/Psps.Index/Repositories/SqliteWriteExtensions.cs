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

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteErrorCode: 19 } sqliteEx
        && sqliteEx.SqliteExtendedErrorCode is 2067 or 1555;
}
