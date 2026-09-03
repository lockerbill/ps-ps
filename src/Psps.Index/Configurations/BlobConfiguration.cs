using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class BlobConfiguration : IEntityTypeConfiguration<Blob>
{
    public void Configure(EntityTypeBuilder<Blob> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("blobs");
        builder.HasKey(b => b.Id);

        builder.Property(b => b.Id).HasColumnName("id");
        builder.Property(b => b.Sha256).HasColumnName("sha256").IsRequired();
        builder.Property(b => b.Md5).HasColumnName("md5").IsRequired();
        builder.Property(b => b.Size).HasColumnName("size");
        builder.Property(b => b.ETag).HasColumnName("etag").IsRequired();
        builder.Property(b => b.ProviderHashKind).HasColumnName("provider_hash_kind");
        builder.Property(b => b.ProviderHash).HasColumnName("provider_hash");
        builder.Property(b => b.PartitionId).HasColumnName("partition_id").IsRequired();
        builder.Property(b => b.ProviderRef).HasColumnName("provider_ref").IsRequired();
        builder.Property(b => b.HolderNodeId).HasColumnName("holder_node_id").IsRequired();
        builder.Property(b => b.RefCount).HasColumnName("ref_count");
        builder.Property(b => b.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(b => b.LastVerifiedAt).HasColumnName("last_verified_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(b => b.VerifyStatus).HasColumnName("verify_status").HasConversion(Conversions.EnumToLowerText<VerifyStatus>()).IsRequired();
        builder.Property(b => b.VerifyDetail).HasColumnName("verify_detail");

        builder.HasIndex(b => new { b.Sha256, b.Size }).HasDatabaseName("ix_blobs_sha256_size");
        builder.HasIndex(b => b.PartitionId).HasDatabaseName("ix_blobs_partition_id");
        builder.HasIndex(b => b.VerifyStatus).HasDatabaseName("ix_blobs_verify_status");

        // Restrict, not cascade: blobs.holder_node_id <-> nodes.blob_id form a cycle between the two
        // tables, and deletes are always explicit repository calls, never DB-driven cascades.
        builder.HasOne<Partition>().WithMany().HasForeignKey(b => b.PartitionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Node>().WithMany().HasForeignKey(b => b.HolderNodeId).OnDelete(DeleteBehavior.Restrict);
    }
}
