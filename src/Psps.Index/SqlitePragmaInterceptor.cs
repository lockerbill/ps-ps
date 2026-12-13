using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Psps.Index;

/// <summary>Applies the SQLite pragmas DS §4 requires on every new connection: WAL journal mode,
/// NORMAL synchronous, foreign keys on, a busy timeout of
/// <see cref="IndexServiceCollectionExtensions.BusyTimeoutSeconds"/>, and a 256MiB mmap window.</summary>
public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    /// <summary>The one pragma that WRITES to the database file: switching journal mode rewrites the header.
    /// Every other pragma here is a property of the connection.</summary>
    private const string JournalMode = "PRAGMA journal_mode=WAL";

    /// <summary>The busy timeout goes first, so it already covers the journal-mode pragma after it, which
    /// reads the database header and can therefore meet a lock held by another connection.</summary>
    private static readonly string[] Pragmas =
    [
        $"PRAGMA busy_timeout={IndexServiceCollectionExtensions.BusyTimeoutSeconds * 1000}",
        JournalMode,
        "PRAGMA synchronous=NORMAL",
        "PRAGMA foreign_keys=ON",
        "PRAGMA mmap_size=268435456",
    ];

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyPragmasAsync(connection, cancellationToken).ConfigureAwait(false);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }

    internal static void ApplyPragmas(DbConnection connection)
    {
        foreach (var pragma in PragmasFor(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = pragma;
            command.ExecuteNonQuery();
        }
    }

    internal static async Task ApplyPragmasAsync(DbConnection connection, CancellationToken ct)
    {
        foreach (var pragma in PragmasFor(connection))
        {
            using var command = connection.CreateCommand();
            command.CommandText = pragma;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The pragmas to run on THIS connection: all of them, minus the journal mode when the
    /// connection was opened read-only.
    ///
    /// <para>EF Core probes for the database's existence on a connection it deliberately opens with
    /// <c>Mode=ReadOnly</c> (<c>SqliteDatabaseCreator.Exists</c>), and a restored index is the one case where
    /// that probe finds a file which is NOT already in WAL mode — <c>VACUUM INTO</c> writes its copy in
    /// SQLite's default journal mode. Switching the mode there means writing the header through a read-only
    /// handle, which fails with "attempt to write a readonly database" and takes the whole start with it. The
    /// writable connection that opens a moment later sets WAL properly, so nothing is lost by leaving it to
    /// that one.</para></summary>
    private static IEnumerable<string> PragmasFor(DbConnection connection)
    {
        var readOnly = connection is SqliteConnection
            && new SqliteConnectionStringBuilder(connection.ConnectionString).Mode == SqliteOpenMode.ReadOnly;

        return readOnly ? Pragmas.Where(p => p != JournalMode) : Pragmas;
    }
}
