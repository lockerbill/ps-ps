using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class SettingConfiguration : IEntityTypeConfiguration<Setting>
{
    public void Configure(EntityTypeBuilder<Setting> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("settings");
        builder.HasKey(s => s.Key);

        builder.Property(s => s.Key).HasColumnName("key");
        builder.Property(s => s.ValueJson).HasColumnName("value_json").IsRequired();
        builder.Property(s => s.UpdatedAt).HasColumnName("updated_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
    }
}
