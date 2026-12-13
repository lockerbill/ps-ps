using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class ReservationConfiguration : IEntityTypeConfiguration<Reservation>
{
    public void Configure(EntityTypeBuilder<Reservation> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("reservations");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Id).HasColumnName("id");
        builder.Property(r => r.PartitionId).HasColumnName("partition_id").IsRequired();
        builder.Property(r => r.Bytes).HasColumnName("bytes");
        builder.Property(r => r.OwnerKind).HasColumnName("owner_kind").IsRequired();
        builder.Property(r => r.OwnerId).HasColumnName("owner_id");
        builder.Property(r => r.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);

        builder.HasOne<Partition>()
            .WithMany()
            .HasForeignKey(r => r.PartitionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(r => r.PartitionId).HasDatabaseName("ix_reservations_partition_id");
        builder.HasIndex(r => new { r.OwnerKind, r.OwnerId }).HasDatabaseName("ix_reservations_owner_kind_owner_id");
    }
}
