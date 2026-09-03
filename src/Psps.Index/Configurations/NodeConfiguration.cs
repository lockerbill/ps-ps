using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class NodeConfiguration : IEntityTypeConfiguration<Node>
{
    public void Configure(EntityTypeBuilder<Node> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("nodes");
        builder.HasKey(n => n.Id);

        builder.Property(n => n.Id).HasColumnName("id");
        builder.Property(n => n.ParentId).HasColumnName("parent_id");
        builder.Property(n => n.Name).HasColumnName("name").IsRequired();
        builder.Property(n => n.Kind).HasColumnName("kind");
        builder.Property(n => n.Path).HasColumnName("path").IsRequired().UseCollation("BINARY");
        builder.Property(n => n.State).HasColumnName("state");
        builder.Property(n => n.Size).HasColumnName("size");
        builder.Property(n => n.ContentType).HasColumnName("content_type");
        builder.Property(n => n.Mtime).HasColumnName("mtime").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(n => n.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(n => n.UpdatedAt).HasColumnName("updated_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(n => n.BlobId).HasColumnName("blob_id");
        builder.Property(n => n.IsCanonical).HasColumnName("is_canonical");
        builder.Property(n => n.UserMetaJson).HasColumnName("user_meta_json");
        builder.Property(n => n.TrashedAt).HasColumnName("trashed_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(n => n.TrashOriginalPath).HasColumnName("trash_original_path");
        builder.Property(n => n.TrashReason).HasColumnName("trash_reason");
        builder.Property(n => n.TrashProviderRef).HasColumnName("trash_provider_ref");

        // DS §3.2 indexes: unique (parent_id, name) and unique (path) filtered to live rows (state = 0 = NodeState.Live),
        // plus (state, trashed_at) and (blob_id).
        builder.HasIndex(n => new { n.ParentId, n.Name })
            .IsUnique()
            .HasFilter("state = 0")
            .HasDatabaseName("ix_nodes_parent_id_name_live");
        builder.HasIndex(n => n.Path)
            .IsUnique()
            .HasFilter("state = 0")
            .HasDatabaseName("ix_nodes_path_live");
        builder.HasIndex(n => new { n.State, n.TrashedAt }).HasDatabaseName("ix_nodes_state_trashed_at");
        builder.HasIndex(n => n.BlobId).HasDatabaseName("ix_nodes_blob_id");

        // Plain FK properties, no navigations: parent_id is self-referencing (volumes have a null parent),
        // blob_id points at the node's own blob. Restrict on delete: deletes are explicit repository calls,
        // never cascades (nodes.blob_id <-> blobs.holder_node_id would otherwise form a cascade cycle).
        builder.HasOne<Node>().WithMany().HasForeignKey(n => n.ParentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Blob>().WithMany().HasForeignKey(n => n.BlobId).OnDelete(DeleteBehavior.Restrict);
    }
}
