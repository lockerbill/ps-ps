using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class RebalancePlanConfiguration : IEntityTypeConfiguration<RebalancePlan>
{
    public void Configure(EntityTypeBuilder<RebalancePlan> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("rebalance_plans");
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Id).HasColumnName("id");
        builder.Property(p => p.Mode).HasColumnName("mode").IsRequired();
        builder.Property(p => p.MovesJson).HasColumnName("moves_json").IsRequired();
        builder.Property(p => p.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(p => p.ExpiresAt).HasColumnName("expires_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(p => p.AppliedJobId).HasColumnName("applied_job_id");

        builder.HasIndex(p => p.ExpiresAt).HasDatabaseName("ix_rebalance_plans_expires_at");
    }
}
