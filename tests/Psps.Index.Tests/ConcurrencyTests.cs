using System.Diagnostics;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;

namespace Psps.Index.Tests;

/// <summary>M12 Task 6c (DS §4, ADR-0035): what one writer holding the index does to everybody else. WAL
/// gives readers their own snapshot, so a reader never waits for, nor fails on, a writer; a second writer
/// waits for the lock — up to the busy timeout — and then proceeds; one that still cannot get it fails with
/// SQLITE_BUSY, which <see cref="SqliteBusy"/> recognises so the HTTP layer can answer a retryable 503.
///
/// <para>The writer that holds the lock is a raw connection from <see cref="IndexInitializer.OpenConnectionAsync"/>
/// — the same connection string and pragmas as every EF-owned connection — kept inside an open
/// <c>BEGIN IMMEDIATE</c>. The repositories run on <see cref="Task.Run(Func{Task})"/> because
/// Microsoft.Data.Sqlite executes synchronously, so a statement stuck on a lock would otherwise stall the test
/// thread instead of letting the test time it.</para></summary>
public sealed class ConcurrencyTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    [Fact]
    public async Task A_reader_does_not_wait_for_an_open_write_transaction_and_a_second_writer_waits_then_succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var holder = await HoldWriteLockAsync("held-1", ct);

        // A reader is served at once, from the last committed snapshot: the held row is not there yet.
        var read = Task.Run(() => ReadAsync("held-1", ct), ct);
        (await read.WaitAsync(TimeSpan.FromSeconds(2), ct)).Should().BeNull("an uncommitted row is invisible to a reader");

        // A second writer cannot take the lock while it is held...
        var write = Task.Run(() => WriteAsync("waiter-1", ct), ct);
        await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
        write.IsCompleted.Should().BeFalse("the write lock is held by the other connection");

        // ...and goes through as soon as the holder commits, well inside the busy timeout.
        await holder.CommitAsync(ct);
        await write.WaitAsync(TimeSpan.FromSeconds(4), ct);

        (await ReadAsync("held-1", ct)).Should().Be("1");
        (await ReadAsync("waiter-1", ct)).Should().Be("2");
    }

    [Fact]
    public async Task A_writer_that_cannot_get_the_lock_within_the_busy_timeout_fails_with_SQLITE_BUSY_after_a_bounded_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var holder = await HoldWriteLockAsync("held-2", ct);

        var watch = Stopwatch.StartNew();
        var write = () => Task.Run(() => WriteAsync("waiter-2", ct), ct);
        var thrown = await write.Should().ThrowAsync<Exception>();
        watch.Stop();

        SqliteBusy.Is(thrown.Which).Should().BeTrue(thrown.Which.ToString());
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(4), "a writer waits out the busy timeout before giving up");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(12), "and the wait is bounded");

        await holder.RollbackAsync(ct);
        (await ReadAsync("waiter-2", ct)).Should().BeNull();
    }

    [Fact]
    public void SqliteBusy_recognises_busy_and_locked_wherever_they_sit_in_the_chain_and_nothing_else()
    {
        SqliteBusy.Is(new SqliteException("database is locked", 5)).Should().BeTrue();
        SqliteBusy.Is(new SqliteException("database table is locked", 6)).Should().BeTrue();
        SqliteBusy.Is(new InvalidOperationException("wrapped", new SqliteException("database is locked", 5))).Should().BeTrue();
        SqliteBusy.Is(new SqliteException("constraint failed", 19)).Should().BeFalse();
        SqliteBusy.Is(new InvalidOperationException("no sqlite here")).Should().BeFalse();
    }

    /// <summary>Opens a connection and takes the write lock: <c>BeginTransaction()</c> is <c>BEGIN IMMEDIATE</c>.
    /// Disposing the holder without committing rolls back, so the connection never goes back to the pool
    /// still inside a transaction.</summary>
    private async Task<LockHolder> HoldWriteLockAsync(string key, CancellationToken ct)
    {
        var connection = await IndexInitializer.OpenConnectionAsync(fixture.DataDir, ct);
        var transaction = connection.BeginTransaction();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO settings (key, value_json, updated_at) VALUES ($key, '1', 0)";
        insert.Parameters.AddWithValue("$key", key);
        await insert.ExecuteNonQueryAsync(ct);
        return new LockHolder(connection, transaction);
    }

    private sealed class LockHolder(SqliteConnection connection, SqliteTransaction transaction) : IAsyncDisposable
    {
        public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

        public Task RollbackAsync(CancellationToken ct) => transaction.RollbackAsync(ct);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task<string?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISettingsRepository>().GetAsync(key, ct);
    }

    private async Task WriteAsync(string key, CancellationToken ct)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISettingsRepository>().SetAsync(key, "2", ct);
    }
}
