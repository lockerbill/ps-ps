using Microsoft.EntityFrameworkCore;
using Psps.Core.Domain;

namespace Psps.Index;

/// <summary>EF Core SQLite context (DS §3.2, §4). Domain classes in <c>Psps.Core.Domain</c> are used
/// directly as entities; all mapping lives in <c>Configurations/*</c> fluent configurations.</summary>
public sealed class PspsDbContext(DbContextOptions<PspsDbContext> options) : DbContext(options)
{
    public DbSet<Partition> Partitions => Set<Partition>();

    public DbSet<Node> Nodes => Set<Node>();

    public DbSet<Blob> Blobs => Set<Blob>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<Setting> Settings => Set<Setting>();

    public DbSet<SchemaMeta> SchemaMetas => Set<SchemaMeta>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PspsDbContext).Assembly);
    }
}
