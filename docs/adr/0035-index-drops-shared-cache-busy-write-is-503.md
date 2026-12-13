# ADR-0035: The index drops shared-cache mode; a write still busy after the timeout is a retryable `503`; S3 upload ids start with a letter or digit

Date: 2026-10-03 · Status: Accepted (M12) · Amends DS §4 (connection string, pragmas), FS §15 (a new `IndexBusy` code) and docs/s3-api.md §8/§9 · Amended by ADR-0036 (M12)

## Context

Two defects were found during M12 Task 6b. Neither came from M12's changes.

1. **"database is locked" as a `500`.** About 2% of runs of sixteen concurrent S3 `DeleteObject` requests
   on a freshly started server answered one `500`. The cause was the index connection string,
   `Data Source=…/psps.db;Cache=Shared;Pooling=true` (DS §4, M1). In shared-cache mode every pooled
   connection shares one page cache and one transaction state, and locks that cache table by table:
   - WAL's main benefit is gone. A reader of a table another connection is writing does not read its own
     snapshot; it gets `SQLITE_LOCKED_SHAREDCACHE`. `busy_timeout` never covers `SQLITE_LOCKED`, so
     Microsoft.Data.Sqlite polls the statement every 150 ms instead. Sixteen deletes ran one after another,
     about 155 ms apart.
   - Opening and closing a pooled connection fails outright while another connection is inside a
     transaction, and nothing retries it. On open, the pragmas fail ("Safety level may not be changed
     inside a transaction", or "SQL logic error"). On close, Microsoft.Data.Sqlite unregisters the
     functions EF Core registered, and that fails with `SQLITE_BUSY` ("unable to delete/modify
     user-function due to active statements", or a bare "database is locked"). These errors were what
     reached the client as `500`. An index-only stress test reproduced them: 3 failed runs of 80 with
     `Cache=Shared`, 0 of 60 without it.
   Separately, a write that really could not get the lock had no mapping either: it was a `500`. And
   because Microsoft.Data.Sqlite's own busy retry is bounded by `Default Timeout` (30 s by default), a write
   could wait half a minute before failing.
2. **Upload ids that start with `-`.** S3 upload ids were 24 random bytes in base64url, so one in 64
   started with `-`. The aws CLI reads `--upload-id -Ab…` as an option, and answers "argument --upload-id:
   expected one argument". One in 64 also started with `_`.

## Decision

1. **No shared cache.** The connection string is `Data Source=<dataDir>/psps.db;Pooling=true;Default
   Timeout=5`. Each connection has its own page cache and WAL snapshot. A reader never waits for a writer.
   A writer waits for the file lock under `busy_timeout`.
2. **One bounded wait of 5 s.** `IndexServiceCollectionExtensions.BusyTimeoutSeconds = 5` sets both SQLite's
   `busy_timeout` (5000 ms) and Microsoft.Data.Sqlite's `Default Timeout`, so the two waits cannot stack to
   30 s. `busy_timeout` is now the first pragma on a new connection, so it also covers `journal_mode`,
   which reads the header. Five seconds was already the DS §4 value. Index transactions are short by rule
   (never across a provider call), so 5 s absorbs a queue of dozens of writers, and a write that still
   cannot get the lock fails well before a client's own timeout.
3. **A write still busy after the wait is a retryable `503`.** `Psps.Index.SqliteBusy.Is` looks for a
   `SqliteException` with code 5 (`SQLITE_BUSY`) or 6 (`SQLITE_LOCKED`) anywhere in the exception chain,
   because EF Core wraps them in `DbUpdateException`. REST answers `503 IndexBusy` with
   `details.retryable: true` and `Retry-After: 1`, logged at Warning. S3 answers `503 SlowDown`, which every
   S3 client retries with backoff. The write that timed out was not applied, so retrying is safe. (Amended in the M12 final-review fix wave: this said "nothing was written", which overclaims — a request that commits in more than one step, such as a buffered part's record, which is two autocommit writes, may have applied the earlier ones; each is one a retry repeats harmlessly.)
4. **S3 upload ids start with a letter or digit.** A new id is one random character from `[A-Za-z0-9]`
   followed by the same 24 random bytes in base64url: 33 characters, the same alphabet, about 198 random
   bits. Ids are opaque and only ever looked up whole, so ids already handed out stay valid.

## Consequences

- Each pooled connection has its own page cache, so memory use grows with the number of open
  connections. For a single user's server that is a few MiB at most.
- Concurrent requests no longer queue behind 150 ms polls. In the sixteen-delete test, a fresh server
  answers all sixteen at once.
- A client can now get `503 IndexBusy` (REST) or `SlowDown` (S3) under heavy write load, where it used to
  get an occasional `500`. Both say: retry.
- Jobs do not retry an index-busy error. A job whose index write waits out the 5 s fails like any other
  error (`failed`, the message in `error`), and `psps jobs requeue` (or the REST requeue) resumes it from
  its checkpoint.
- A raw connection must never go back to the pool inside a transaction. Open the transaction with
  `BeginTransaction()` (Microsoft.Data.Sqlite rolls it back on close), not with a raw `BEGIN`. The tests
  that hold the write lock do this.
- `aws s3api upload-part --upload-id <id>` works as written for every new id. The conformance test uses
  that form again.
