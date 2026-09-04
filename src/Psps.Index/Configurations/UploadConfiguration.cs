using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class UploadConfiguration : IEntityTypeConfiguration<Upload>
{
    public void Configure(EntityTypeBuilder<Upload> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("uploads");
        builder.HasKey(u => u.Id);

        builder.Property(u => u.Id).HasColumnName("id");
        builder.Property(u => u.Kind).HasColumnName("kind").IsRequired();
        builder.Property(u => u.Path).HasColumnName("path").IsRequired();
        builder.Property(u => u.PartitionId).HasColumnName("partition_id").IsRequired();
        builder.Property(u => u.DeclaredSize).HasColumnName("declared_size");
        builder.Property(u => u.ExpectedSha256).HasColumnName("expected_sha256");
        builder.Property(u => u.ContentType).HasColumnName("content_type");
        builder.Property(u => u.Mtime).HasColumnName("mtime").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(u => u.UserMetaJson).HasColumnName("user_meta_json");
        builder.Property(u => u.PartSize).HasColumnName("part_size");
        builder.Property(u => u.NextPart).HasColumnName("next_part");
        builder.Property(u => u.BytesReceived).HasColumnName("bytes_received");
        builder.Property(u => u.HashState).HasColumnName("hash_state").IsRequired();
        builder.Property(u => u.ProviderSessionJson).HasColumnName("provider_session_json").IsRequired();
        builder.Property(u => u.Overwrite).HasColumnName("overwrite");
        builder.Property(u => u.ApiKeyId).HasColumnName("api_key_id").IsRequired();
        builder.Property(u => u.S3UploadId).HasColumnName("s3_upload_id");
        builder.Property(u => u.TempPath).HasColumnName("temp_path").IsRequired();
        builder.Property(u => u.ReservationId).HasColumnName("reservation_id");
        builder.Property(u => u.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(u => u.LastActivityAt).HasColumnName("last_activity_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(u => u.ExpiresAt).HasColumnName("expires_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);

        // Plain FK property, no navigation: deletes are explicit repository calls, never cascades from the
        // partition side (an upload session must be aborted/completed before its partition can be removed).
        builder.HasOne<Partition>().WithMany().HasForeignKey(u => u.PartitionId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(u => u.ExpiresAt).HasDatabaseName("ix_uploads_expires_at");
        builder.HasIndex(u => u.ApiKeyId).HasDatabaseName("ix_uploads_api_key_id");
        builder.HasIndex(u => u.S3UploadId)
            .IsUnique()
            .HasFilter("s3_upload_id IS NOT NULL")
            .HasDatabaseName("ix_uploads_s3_upload_id");
    }
}
