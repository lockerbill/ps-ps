using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Psps.Core.Domain;

namespace Psps.Index.Configurations;

internal sealed class JobConfiguration : IEntityTypeConfiguration<Job>
{
    public void Configure(EntityTypeBuilder<Job> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("jobs");
        builder.HasKey(j => j.Id);

        builder.Property(j => j.Id).HasColumnName("id");
        builder.Property(j => j.Kind).HasColumnName("kind").IsRequired();
        builder.Property(j => j.Status).HasColumnName("status").IsRequired();
        builder.Property(j => j.ParamsJson).HasColumnName("params_json").IsRequired();
        builder.Property(j => j.ProgressJson).HasColumnName("progress_json");
        builder.Property(j => j.CheckpointJson).HasColumnName("checkpoint_json");
        builder.Property(j => j.Error).HasColumnName("error");
        builder.Property(j => j.ResultJson).HasColumnName("result_json");
        builder.Property(j => j.PartitionIdsJson).HasColumnName("partition_ids_json").IsRequired();
        builder.Property(j => j.LockedPrefixesJson).HasColumnName("locked_prefixes_json").IsRequired();
        builder.Property(j => j.CreatedAt).HasColumnName("created_at").HasConversion(Conversions.DateTimeOffsetToUnixMs);
        builder.Property(j => j.StartedAt).HasColumnName("started_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(j => j.FinishedAt).HasColumnName("finished_at").HasConversion(Conversions.NullableDateTimeOffsetToUnixMs);
        builder.Property(j => j.CancelRequested).HasColumnName("cancel_requested");

        builder.HasIndex(j => new { j.Status, j.CreatedAt }).HasDatabaseName("ix_jobs_status_created_at");
        builder.HasIndex(j => new { j.Kind, j.Status }).HasDatabaseName("ix_jobs_kind_status");
    }
}
