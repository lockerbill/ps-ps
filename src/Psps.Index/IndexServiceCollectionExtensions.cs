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
        services.AddScoped<ISettingsRepository, SettingsRepository>();
        services.AddScoped<ISchemaMetaRepository, SchemaMetaRepository>();
        services.AddScoped<IReservationRepository, ReservationRepository>();
        services.AddScoped<IPlacementRuleRepository, PlacementRuleRepository>();
        services.AddScoped<IJobRepository, JobRepository>();
        services.AddScoped<IUploadRepository, UploadRepository>();
        services.AddScoped<IRebalancePlanRepository, RebalancePlanRepository>();
        services.AddScoped<IIndexSnapshotRepository, IndexSnapshotRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        return services;
    }

    /// <summary>The one connection string every reader of <c>&lt;dataDir&gt;/psps.db</c> must use — EF's
    /// pooled context and the raw connections opened by <see cref="IndexInitializer.OpenConnectionAsync"/> and
    /// the server's settings configuration provider alike, so they share the same pool and cache mode.</summary>
    public static string BuildConnectionString(string dataDir)
    {
        var normalized = dataDir.TrimEnd('/', '\\');
        return $"Data Source={normalized}/psps.db;Cache=Shared;Pooling=true";
    }
}
