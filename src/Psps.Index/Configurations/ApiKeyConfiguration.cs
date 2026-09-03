using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class ApiKeyConfiguration : IEntityTypeConfiguration<ApiKey>
{
    public void Configure(EntityTypeBuilder<ApiKey> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("api_keys");
        builder.HasKey(k => k.Id);

        builder.Property(k => k.Id).HasColumnName("id");
        builder.Property(k => k.Name).HasColumnName("name").IsRequired();
        builder.Property(k => k.Prefix).HasColumnName("prefix").IsRequired();
        builder.Property(k => k.Hash).HasColumnName("hash").IsRequired();
        builder.Property(k => k.Scope).HasColumnName("scope").HasConversion(Conversions.EnumToLowerText<ApiScope>()).IsRequired();
        builder.Property(k => k.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(k => k.LastUsedAt).HasColumnName("last_used_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(k => k.RevokedAt).HasColumnName("revoked_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);

        builder.HasIndex(k => k.Prefix).HasDatabaseName("ix_api_keys_prefix");
    }
}
