using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence.Configurations;

public class SyncErrorLogConfiguration : IEntityTypeConfiguration<SyncErrorLog>
{
    public void Configure(EntityTypeBuilder<SyncErrorLog> builder)
    {
        builder.ToTable("sync_error_logs");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Id)
            .HasColumnName("id");

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();

        builder.Property(e => e.UserId)
            .HasColumnName("user_id");

        builder.Property(e => e.JobId)
            .HasColumnName("job_id");

        builder.Property(e => e.JobType)
            .HasColumnName("job_type")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(e => e.AppId)
            .HasColumnName("app_id");

        builder.Property(e => e.Queue)
            .HasColumnName("queue")
            .HasMaxLength(128);

        builder.Property(e => e.RetryCount)
            .HasColumnName("retry_count")
            .IsRequired();

        builder.Property(e => e.ErrorMessage)
            .HasColumnName("error_message")
            .HasMaxLength(2000)
            .IsRequired();

        builder.Property(e => e.ExceptionType)
            .HasColumnName("exception_type")
            .HasMaxLength(256);

        builder.HasIndex(e => e.CreatedAt)
            .HasDatabaseName("ix_sync_error_logs_created_at");

        builder.HasIndex(e => new { e.UserId, e.CreatedAt })
            .IsDescending(false, true)
            .HasDatabaseName("ix_sync_error_logs_user_id_created_at");
    }
}
