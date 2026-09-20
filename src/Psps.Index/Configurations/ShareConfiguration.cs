using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class ShareConfiguration : IEntityTypeConfiguration<Share>
{
    public void Configure(EntityTypeBuilder<Share> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("shares");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.Id).HasColumnName("id");
        builder.Property(s => s.TokenHash).HasColumnName("token_hash").IsRequired();
        builder.Property(s => s.NodeId).HasColumnName("node_id").IsRequired();
        builder.Property(s => s.ExpiresAt).HasColumnName("expires_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(s => s.MaxDownloads).HasColumnName("max_downloads");
        builder.Property(s => s.Downloads).HasColumnName("downloads").HasDefaultValue(0);
        builder.Property(s => s.PasswordHash).HasColumnName("password_hash");
        builder.Property(s => s.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(s => s.RevokedAt).HasColumnName("revoked_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(s => s.LastAccessAt).HasColumnName("last_access_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);

        builder.HasIndex(s => s.TokenHash).IsUnique().HasDatabaseName("ix_shares_token_hash");
        builder.HasIndex(s => s.NodeId).HasDatabaseName("ix_shares_node_id");

        // ON DELETE CASCADE, unlike the RESTRICT FKs that guard user data — this is the third cascade in the
        // schema, beside upload_parts.upload_id and index_snapshots.partition_id, and for the same reason:
        // a share is a link to user data, never user data itself, so a purged node must take its dangling
        // shares with it rather than be refused by them (DS §3.2).
        builder.HasOne<Node>().WithMany().HasForeignKey(s => s.NodeId).OnDelete(DeleteBehavior.Cascade);
    }
}
