using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Psps.Index;

/// <summary>Lets `dotnet ef` construct a <see cref="PspsDbContext"/> at design time (no running host / DI
/// container). Data directory comes from the `PSPS_DATADIR` environment variable, defaulting to `./.data`.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PspsDbContext>
{
    public PspsDbContext CreateDbContext(string[] args)
    {
        var dataDir = Environment.GetEnvironmentVariable("PSPS_DATADIR");
        if (string.IsNullOrEmpty(dataDir))
        {
            dataDir = "./.data";
        }

        Directory.CreateDirectory(dataDir);
        var connectionString = IndexServiceCollectionExtensions.BuildConnectionString(dataDir);

        var optionsBuilder = new DbContextOptionsBuilder<PspsDbContext>();
        optionsBuilder.UseSqlite(connectionString);

        return new PspsDbContext(optionsBuilder.Options);
    }
}
