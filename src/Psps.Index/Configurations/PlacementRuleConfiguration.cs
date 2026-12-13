using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class PlacementRuleConfiguration : IEntityTypeConfiguration<PlacementRuleRow>
{
    public void Configure(EntityTypeBuilder<PlacementRuleRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("placement_rules");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Id).HasColumnName("id");
        builder.Property(r => r.Ordinal).HasColumnName("ordinal");
        builder.Property(r => r.Name).HasColumnName("name").IsRequired();
        builder.Property(r => r.Enabled).HasColumnName("enabled");
        builder.Property(r => r.MatchJson).HasColumnName("match_json").IsRequired();
        builder.Property(r => r.TargetsJson).HasColumnName("targets_json").IsRequired();
        builder.Property(r => r.Fallback).HasColumnName("fallback").IsRequired();

        builder.HasIndex(r => r.Ordinal).IsUnique().HasDatabaseName("ix_placement_rules_ordinal");
    }
}
