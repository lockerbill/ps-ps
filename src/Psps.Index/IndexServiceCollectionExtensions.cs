using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Index.Repositories;

namespace Psps.Index;

public static class IndexServiceCollectionExtensions
{
    /// <summary>Registers the scoped <see cref="PspsDbContext"/> (SQLite, pragmas applied via
    /// <see cref="SqlitePragmaInterceptor"/>), the index repositories, and <see cref="IUnitOfWork"/>.
    /// Does not apply migrations — call <see cref="IndexInitializer.MigrateAsync"/> at startup for that.</summary>
    public static IServiceCollection AddPspsIndex(this IServiceCollection services, string dataDir)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(dataDir);

        Directory.CreateDirectory(dataDir);
        var connectionString = BuildConnectionString(dataDir);

        services.AddDbContext<PspsDbContext>(options =>
        {
            options.UseSqlite(connectionString);
            options.AddInterceptors(new SqlitePragmaInterceptor());
        });

        services.AddScoped<INodeRepository, NodeRepository>();
        services.AddScoped<IBlobRepository, BlobRepository>();
        services.AddScoped<IPartitionRepository, PartitionRepository>();
        services.AddScoped<IApiKeyRepository, ApiKeyRepository>();
        services.AddScoped<IS3CredentialRepository, S3CredentialRepository>();
        services.AddScoped<IShareRepository, ShareRepository>();
        services.AddScoped<ISettingsRepository, SettingsRepository>();
        services.AddScoped<ISchemaMetaRepository, SchemaMetaRepository>();
        services.AddScoped<IReservationRepository, ReservationRepository>();
        services.AddScoped<IPlacementRuleRepository, PlacementRuleRepository>();
        services.AddScoped<IJobRepository, JobRepository>();
        services.AddScoped<IUploadRepository, UploadRepository>();
        services.AddScoped<IRebalancePlanRepository, RebalancePlanRepository>();
        services.AddScoped<IIndexSnapshotRepository, IndexSnapshotRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // The snapshot's VACUUM INTO (DS §4, §8.8) opens a raw connection of its own rather than borrowing
        // the scoped DbContext's, so it holds no per-request state and is registered once.
        services.AddSingleton<IIndexExporter>(_ => new SqliteIndexExporter(dataDir));

        return services;
    }

    /// <summary>How long a write waits for the index's write lock before it fails with SQLITE_BUSY (DS §4,
    /// ADR-0035): both SQLite's own <c>busy_timeout</c> (<see cref="SqlitePragmaInterceptor"/>) and
    /// Microsoft.Data.Sqlite's <c>Default Timeout</c>, which bounds its own retry of a busy statement — left at
    /// its 30 s default, that retry would stretch the wait to half a minute. Index transactions are short by
    /// rule (never across a provider call, DS §4) and take milliseconds, so five seconds absorbs a queue of
    /// dozens of concurrent writers, while a write that still cannot get the lock fails soon enough for the
    /// client's own retry (a retryable <c>503</c>, FS §15) to take over.</summary>
    public const int BusyTimeoutSeconds = 5;

    /// <summary>The one connection string every reader of <c>&lt;dataDir&gt;/psps.db</c> must use — EF's
    /// pooled context and the raw connections opened by <see cref="IndexInitializer.OpenConnectionAsync"/> and
    /// the server's settings configuration provider alike, so they share the same pool.
    ///
    /// <para>No <c>Cache=Shared</c> (ADR-0035). Shared-cache connections share one page cache and lock it table
    /// by table, which takes away WAL's concurrency — a reader waits for any writer of its table — and answers
    /// contention with SQLITE_LOCKED, which <c>busy_timeout</c> never covers. They also share transaction
    /// state, so a pooled connection being opened (its pragmas) or closed (EF's functions unregistered) while
    /// another is mid-transaction fails outright, outside any retry: that was the <c>500</c>. Each connection
    /// now has its own cache and WAL snapshot: readers never wait, and writers queue on the file lock under
    /// the busy timeout.</para></summary>
    public static string BuildConnectionString(string dataDir)
    {
        var normalized = dataDir.TrimEnd('/', '\\');
        return $"Data Source={normalized}/psps.db;Pooling=true;Default Timeout={BusyTimeoutSeconds}";
    }
}
