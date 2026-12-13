using Microsoft.Data.Sqlite;

namespace Psps.Index;

/// <summary>The one connection type for <c>&lt;dataDir&gt;/psps.db</c> (DS §4, ADR-0036): a pooled
/// <see cref="SqliteConnection"/> whose <see cref="Open"/> runs one at a time across the process. Create it
/// with <see cref="IndexServiceCollectionExtensions.CreateConnection"/>.
///
/// <para>Why one at a time: Microsoft.Data.Sqlite's pool can hand one SQLite handle to two connections.
/// <c>SqliteConnectionFactory.GetConnection</c> takes an inner connection from the pool under the pool's lock,
/// then marks it in use outside that lock, in two steps: <c>SqliteConnectionInternal.Activate</c> sets
/// <c>_active</c> and only then records the outer connection in a weak reference. Meanwhile another
/// <c>Open</c> that finds the pool empty calls <c>SqliteConnectionPool.ReclaimLeakedConnections</c>, which
/// takes back every inner connection that is active but has no outer connection — the definition of a
/// connection leaked by a caller that never closed it, and also of one caught between those two steps. The
/// reclaim unregisters EF Core's functions and collation from the handle while its new owner is using it
/// (SQLITE_BUSY: "unable to delete/modify collation sequence due to active statements", or a bare "database is
/// locked" when the owner's own statement overwrote the error code in between), then pushes the handle onto
/// the idle stack, and the next <c>Open</c> hands it to a second connection: two requests on one handle, one
/// transaction state. Both steps and the reclaim run only inside <c>Open</c> (and <c>ClearPool</c>, which the
/// server never calls), so serialising <c>Open</c> closes the window. Closing needs no gate: returning a
/// connection to the pool happens entirely under the pool's lock.</para>
///
/// <para>The gate costs little: <c>Open</c> on a pooled connection pops it and re-registers EF's functions,
/// microseconds of work, and opening a brand-new handle already ran under the pool's lock. The pragmas
/// (<see cref="SqlitePragmaInterceptor"/>) run after <c>Open</c> returns, outside the gate. Turning pooling off
/// instead was measured at about thirty times slower per index read, because every read would open the file,
/// rerun the pragmas and reparse the schema.</para></summary>
public sealed class IndexSqliteConnection(string connectionString) : SqliteConnection(connectionString)
{
    private static readonly Lock OpenGate = new();

    /// <summary><see cref="System.Data.Common.DbConnection.OpenAsync(CancellationToken)"/> is not overridden
    /// by Microsoft.Data.Sqlite and calls this synchronously, so EF Core's async opens pass through the gate
    /// too.</summary>
    public override void Open()
    {
        lock (OpenGate)
        {
            base.Open();
        }
    }
}
