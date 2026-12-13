using Microsoft.Data.Sqlite;

namespace Psps.Index;

/// <summary>Recognises an index that was too busy to answer (DS §4, ADR-0035): a <see cref="SqliteException"/>
/// with <c>SQLITE_BUSY</c> (5) or <c>SQLITE_LOCKED</c> (6) anywhere in the exception chain — EF Core wraps
/// what SQLite raises inside <c>SaveChanges</c> in a <c>DbUpdateException</c>, so the code is rarely on the
/// outermost exception. Only a write that waited out the busy timeout and still found the lock taken gets
/// this far; the HTTP layer answers it as a retryable <c>503</c>, never a <c>500</c>.</summary>
public static class SqliteBusy
{
    private const int SqliteBusyCode = 5;
    private const int SqliteLockedCode = 6;

    public static bool Is(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: SqliteBusyCode or SqliteLockedCode })
            {
                return true;
            }
        }

        return false;
    }
}
