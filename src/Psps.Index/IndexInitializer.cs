using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index;

/// <summary>Startup migration (DS §4): applies EF Core migrations and stamps
/// <see cref="SchemaMetaKeys.IndexFormatVersion"/> the first time the database is created.</summary>
public static class IndexInitializer
{
    public static async Task MigrateAsync(IServiceProvider serviceProvider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        await using var scope = serviceProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);

        var schemaMeta = scope.ServiceProvider.GetRequiredService<ISchemaMetaRepository>();
        var existing = await schemaMeta.GetAsync(SchemaMetaKeys.IndexFormatVersion, ct).ConfigureAwait(false);
        if (existing is null)
        {
            await schemaMeta.SetAsync(SchemaMetaKeys.IndexFormatVersion, "1", ct).ConfigureAwait(false);
        }
    }

    /// <summary>Opens a raw ADO.NET connection to `<paramref name="dataDir"/>/psps.db` with the DS §4
    /// pragmas applied (same pragmas <see cref="SqlitePragmaInterceptor"/> applies to EF-owned connections).
    /// For tooling that needs a connection outside the DI-registered <see cref="PspsDbContext"/> (e.g. a
    /// future snapshot/VACUUM INTO step) — callers own disposal.</summary>
    public static async Task<SqliteConnection> OpenConnectionAsync(string dataDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);

        Directory.CreateDirectory(dataDir);
        var connectionString = IndexServiceCollectionExtensions.BuildConnectionString(dataDir);
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await SqlitePragmaInterceptor.ApplyPragmasAsync(connection, ct).ConfigureAwait(false);
        return connection;
    }
}
