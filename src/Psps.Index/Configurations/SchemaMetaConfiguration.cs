using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class SchemaMetaConfiguration : IEntityTypeConfiguration<SchemaMeta>
{
    public void Configure(EntityTypeBuilder<SchemaMeta> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("schema_meta");
        builder.HasKey(m => m.Key);

        builder.Property(m => m.Key).HasColumnName("key");
        builder.Property(m => m.Value).HasColumnName("value").IsRequired();
    }
}
