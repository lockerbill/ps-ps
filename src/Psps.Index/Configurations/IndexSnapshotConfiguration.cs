using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class IndexSnapshotConfiguration : IEntityTypeConfiguration<IndexSnapshot>
{
    public void Configure(EntityTypeBuilder<IndexSnapshot> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("index_snapshots");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.Id).HasColumnName("id");
        builder.Property(s => s.PartitionId).HasColumnName("partition_id").IsRequired();
        builder.Property(s => s.Name).HasColumnName("name").IsRequired();
        builder.Property(s => s.ProviderRef).HasColumnName("provider_ref").IsRequired();
        builder.Property(s => s.Size).HasColumnName("size");
        builder.Property(s => s.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);

        builder.HasIndex(s => new { s.PartitionId, s.CreatedAt }).HasDatabaseName("ix_index_snapshots_partition_id_created_at");

        // Cascade, unlike every other partition FK: a snapshot row records a BACKUP of the index, not user
        // data, so it must never be what refuses to remove a partition.
        builder.HasOne<Partition>().WithMany().HasForeignKey(s => s.PartitionId).OnDelete(DeleteBehavior.Cascade);
    }
}
