using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class UploadPartConfiguration : IEntityTypeConfiguration<UploadPart>
{
    public void Configure(EntityTypeBuilder<UploadPart> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("upload_parts");
        builder.HasKey(p => new { p.UploadId, p.PartNumber });

        builder.Property(p => p.UploadId).HasColumnName("upload_id");
        builder.Property(p => p.PartNumber).HasColumnName("part_number");
        builder.Property(p => p.Size).HasColumnName("size");
        builder.Property(p => p.Md5).HasColumnName("md5").IsRequired();
        builder.Property(p => p.Status).HasColumnName("status").IsRequired();
        builder.Property(p => p.BufferFile).HasColumnName("buffer_file");

        builder.HasOne<Upload>().WithMany().HasForeignKey(p => p.UploadId).OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(p => p.Status).HasDatabaseName("ix_upload_parts_status");
        builder.HasIndex(p => new { p.UploadId, p.Status }).HasDatabaseName("ix_upload_parts_upload_id_status");
    }
}
