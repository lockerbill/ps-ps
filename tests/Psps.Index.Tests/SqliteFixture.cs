using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Psps.Index.Tests;

/// <summary>One temp `psps.db` per test class: creates a unique temp directory, runs the real
/// AddPspsIndex + MigrateAsync startup path once, and deletes the directory on dispose. Tests within a
/// class share this database, so they must use distinct paths/names/ids to avoid colliding.</summary>
public sealed class SqliteFixture : IAsyncLifetime
{
    private ServiceProvider? _services;

    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "psps-index-tests", Guid.NewGuid().ToString("N"));

    private ServiceProvider Services => _services ?? throw new InvalidOperationException("Fixture not initialized.");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(DataDir);

        var collection = new ServiceCollection();
        collection.AddPspsIndex(DataDir);
        _services = collection.BuildServiceProvider();

        await IndexInitializer.MigrateAsync(_services, CancellationToken.None).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync().ConfigureAwait(false);
        }

        // "Cache=Shared;Pooling=true" keeps SQLite connections pooled after the DbContext is disposed;
        // release them or the temp directory below is still locked on Windows.
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(DataDir))
        {
            Directory.Delete(DataDir, recursive: true);
        }
    }

    public IServiceScope CreateScope() => Services.CreateScope();
}
