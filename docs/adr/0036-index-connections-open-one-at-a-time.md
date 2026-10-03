# ADR-0036: Index connections open one at a time

Date: 2026-10-03 · Status: Accepted (M12) · Amends DS §4 (how index connections are created) and ADR-0035

## Context

After ADR-0035 dropped `Cache=Shared`, a Perf run of sixteen concurrent S3 deletes on a freshly started
server still answered one `503 SlowDown` about once in 25 to 50 rounds. The request's READ had failed, after
it had its rows, while EF Core closed the connection: `SqliteConnection.Close` → `SqliteConnectionPool.Return`
→ `SqliteConnection.Deactivate`, with `SQLITE_BUSY` "unable to delete/modify collation sequence due to active
statements" or a bare "database is locked". That broke FS §15: reads never get `IndexBusy`/`SlowDown`.

`Deactivate` unregisters the functions and the `EF_DECIMAL` collation EF Core registers on every connection
(`SqliteRelationalConnection.InitializeDbConnection`); SQLite refuses to change them while the handle has a
running statement. A handle whose only user has just finished a read has none. It had a second user.

The pool in Microsoft.Data.Sqlite 10.0.11 can hand one handle to two connections:

- `SqliteConnectionFactory.GetConnection` takes an inner connection from the pool under the pool's lock, then,
  outside the lock, calls `SqliteConnectionInternal.Activate`, which sets `_active` and only then stores the
  outer connection in a weak reference.
- `SqliteConnectionPool.GetConnection`, when the pool has no idle connection, calls
  `ReclaimLeakedConnections`. It takes back every inner connection that is `_active` with no reachable outer
  connection — meant for connections a caller dropped without closing, but also true of one caught between
  the two steps above. Taking it back calls `Deactivate` on the new owner (unregistering its functions while it
  runs its pragmas or a query), then pushes the handle onto the idle stack, and the next `Open` hands it to a
  second connection. Two requests then share one handle, its statements and its transaction state.

The reclaim runs only when the pool must grow, so it showed on fresh servers under a burst. The window is a
few instructions, but a fact that repeatedly empties the pool and has 64 threads open and close index
connections through EF finds it on every run, within 1 to 8 seconds (10 of 10 runs; 2 of 3 inside the full
index suite). Seen there: the same "database is locked" from `Deactivate` on close and on open, the stack
`Open` → `GetConnection` → `ReclaimLeakedConnections` → `Return` → `Deactivate`, and a handle held by two open
connections at once.

## Decision

Every connection to `psps.db` is an `IndexSqliteConnection`, a `SqliteConnection` whose `Open` holds one
process-wide lock. EF Core gets an instance per scope (`UseSqlite(connection, contextOwnsConnection: true)`);
raw connections come from `IndexServiceCollectionExtensions.CreateConnection` (used by
`IndexInitializer.OpenConnectionAsync`, the snapshot exporter, and the settings configuration provider).
`DbConnection.OpenAsync` calls `Open`, so async opens take the lock too.

With opens serialised, a connection's `Activate` finishes before any other `Open` can look for leaked
connections, so the reclaim only ever finds real leaks. Returning a connection needs no lock of ours: the pool
does it entirely under its own. The pragmas run after `Open`, outside the lock. `SqliteConnection.ClearPool`
also reclaims, so it is called only when nothing is opening; the server never calls it, and tests call it after
the host has stopped.

Rejected:

- **Pooling off.** No pool, no race. Measured with the index repositories: 3000 sequential reads took about
  13 s instead of 0.5–1 s, 300 writes about 5–10 s instead of 0.1–0.2 s, and 16×300 parallel reads about 4 s
  instead of 0.3–0.4 s, because every operation opens the file, reruns the pragmas, reparses the schema, and the
  last close checkpoints the WAL.
- **Catching the failure in `Deactivate` and retrying.** It hides the symptom and keeps the cause: the handle
  still goes back to the pool while in use, and two connections still share it.
- **Not registering the functions.** EF Core registers them itself, and without them the shared handle would
  only fail later and less visibly.

## Consequences

- An index read no longer fails while its connection is opened or returned. FS §15 holds again: reads never
  answer `IndexBusy` or `SlowDown`. Writes keep ADR-0035's bounded wait and `503`.
- Opens queue on one lock. An open of a pooled connection is microseconds of work (pop it, re-register EF's
  functions); a new handle already opened under the pool's lock. The same benchmarks showed no measurable
  difference with or without the lock.
- A connection to `psps.db` must not be opened as a plain `SqliteConnection`. Code and tests that open one use
  `CreateConnection`. A plain `SqliteConnection` on the connection string is still fine for `ClearPool`.
- The workaround depends on Microsoft.Data.Sqlite's pool internals. If a later version marks connections in use
  under the pool's lock, the lock becomes unnecessary but stays harmless. `ConnectionPoolTests` keeps checking
  the behaviour.
