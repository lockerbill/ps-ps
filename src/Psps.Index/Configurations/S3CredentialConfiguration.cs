using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class S3CredentialConfiguration : IEntityTypeConfiguration<S3Credential>
{
    public void Configure(EntityTypeBuilder<S3Credential> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("s3_credentials");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id).HasColumnName("id");
        builder.Property(c => c.Name).HasColumnName("name").IsRequired();
        builder.Property(c => c.AccessKeyId).HasColumnName("access_key_id").IsRequired();
        builder.Property(c => c.SecretEncrypted).HasColumnName("secret_encrypted").IsRequired();
        builder.Property(c => c.Scope).HasColumnName("scope").HasConversion(Conversions.EnumToLowerText<ApiScope>()).IsRequired();
        builder.Property(c => c.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(c => c.LastUsedAt).HasColumnName("last_used_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(c => c.RevokedAt).HasColumnName("revoked_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);

        builder.HasIndex(c => c.AccessKeyId).HasDatabaseName("ux_s3_credentials_access_key_id").IsUnique();
    }
}
