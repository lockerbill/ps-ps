using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class PartitionConfiguration : IEntityTypeConfiguration<Partition>
{
    public void Configure(EntityTypeBuilder<Partition> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("partitions");
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Id).HasColumnName("id");
        builder.Property(p => p.Name).HasColumnName("name").IsRequired();
        builder.Property(p => p.Provider).HasColumnName("provider").IsRequired();
        builder.Property(p => p.Root).HasColumnName("root").IsRequired();
        builder.Property(p => p.State).HasColumnName("state").HasConversion(Conversions.EnumToLowerText<PartitionState>()).IsRequired();
        builder.Property(p => p.CapacityBytes).HasColumnName("capacity_bytes");
        builder.Property(p => p.CapacityOverrideBytes).HasColumnName("capacity_override_bytes");
        builder.Property(p => p.CapacityShrunkBytes).HasColumnName("capacity_shrunk_bytes");
        builder.Property(p => p.UsedBytes).HasColumnName("used_bytes");
        builder.Property(p => p.ReservedBytes).HasColumnName("reserved_bytes");
        builder.Property(p => p.ProviderUsedBytes).HasColumnName("provider_used_bytes");
        builder.Property(p => p.HeadroomBytes).HasColumnName("headroom_bytes");
        builder.Property(p => p.HeadroomPercent).HasColumnName("headroom_percent");
        builder.Property(p => p.Priority).HasColumnName("priority");
        builder.Property(p => p.Tags)
            .HasColumnName("tags")
            .HasConversion(Conversions.StringListToJson, Conversions.StringListComparer)
            .IsRequired();
        builder.Property(p => p.ConfigJson).HasColumnName("config_json").IsRequired();
        builder.Property(p => p.HealthOk).HasColumnName("health_ok");
        builder.Property(p => p.HealthCheckedAt).HasColumnName("health_checked_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(p => p.HealthError).HasColumnName("health_error");
        builder.Property(p => p.AuthFailure).HasColumnName("auth_failure");
        builder.Property(p => p.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(p => p.UpdatedAt).HasColumnName("updated_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(p => p.Drained).HasColumnName("drained");
        builder.Property(p => p.PreviousState).HasColumnName("previous_state");

        builder.HasIndex(p => p.Name).IsUnique().HasDatabaseName("ix_partitions_name");
    }
}
