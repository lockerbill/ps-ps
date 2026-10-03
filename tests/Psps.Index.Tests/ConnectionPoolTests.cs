using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Psps.Index.Tests;

/// <summary>M12 Task 6e (DS §4, ADR-0036): an index connection, once opened, is the only user of its SQLite
/// handle until it is closed.
///
/// <para>Microsoft.Data.Sqlite's pool can break that on its own. When a pool has no idle connection it first
/// looks for "leaked" ones — an inner connection marked active whose outer <see cref="SqliteConnection"/> it
/// cannot reach — and takes them back. A connection another thread has just been handed is briefly in exactly
/// that state: it is marked active a moment before its outer connection is recorded, and that happens outside
/// the pool's lock. Taken back, its EF functions and collation are unregistered under the feet of the thread
/// using it (SQLITE_BUSY "unable to delete/modify … due to active statements", or "database is locked"), and it
/// is pushed onto the idle stack while still in use, so the next open hands the same handle to a second
/// connection. That only happens while a pool grows, which is why a fresh server under a burst of requests
/// showed it.</para>
///
/// <para>The window is a few instructions wide, so the fact repeats the dangerous moment many times: bursts of
/// threads opening and closing index connections through the real EF path, several times each, on a pool
/// emptied before each burst. The churn matters: connections returned and taken again keep the pool's lock
/// changing hands quickly while new ones are still being added, which is when a thread looking for leaked
/// connections can catch one that is half handed out. Every opened connection records its SQLite handle while
/// it is open; seeing a handle that is already taken, or any exception from opening or closing, fails the
/// fact.</para></summary>
public sealed class ConnectionPoolTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private const int Threads = 64;
    private const int OpensPerThreadPerBurst = 4;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    [Fact]
    public void Concurrent_opens_on_a_growing_pool_never_hand_one_sqlite_handle_to_two_connections()
    {
        var connectionString = IndexServiceCollectionExtensions.BuildConnectionString(fixture.DataDir);
        var owners = new ConcurrentDictionary<nint, int>();
        var failures = new ConcurrentQueue<string>();
        var watch = Stopwatch.StartNew();
        var bursts = 0;
        var stop = false;

        // The post-phase action runs while every thread is parked at the barrier: no connection is open, so
        // emptying the pool there is safe, and the next burst grows a fresh pool from nothing.
        using var barrier = new Barrier(Threads, _ =>
        {
            bursts++;
            using (var connection = new SqliteConnection(connectionString))
            {
                SqliteConnection.ClearPool(connection);
            }

            stop = !failures.IsEmpty || watch.Elapsed > Budget;
        });

        var threads = Enumerable.Range(0, Threads).Select(id => new Thread(() =>
        {
            while (true)
            {
                barrier.SignalAndWait();
                if (stop)
                {
                    return;
                }

                try
                {
                    OpenAndClose(id, owners, failures);
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex.ToString());
                }
            }
        })).ToList();

        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());

        failures.Should().BeEmpty($"no index connection may share its SQLite handle or fail to open or close ({bursts} bursts of {Threads})");
    }

    private void OpenAndClose(int id, ConcurrentDictionary<nint, int> owners, ConcurrentQueue<string> failures)
    {
        using var scope = fixture.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<PspsDbContext>().Database;
        for (var open = 0; open < OpensPerThreadPerBurst; open++)
        {
            database.OpenConnection();
            try
            {
                var handle = ((SqliteConnection)database.GetDbConnection()).Handle!.DangerousGetHandle();
                if (!owners.TryAdd(handle, id))
                {
                    failures.Enqueue($"connection {id} was handed the SQLite handle connection {owners.GetValueOrDefault(handle)} still holds");
                    return;
                }

                owners.TryRemove(new KeyValuePair<nint, int>(handle, id));
            }
            finally
            {
                database.CloseConnection();
            }
        }
    }
}
