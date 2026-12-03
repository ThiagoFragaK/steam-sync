namespace SteamSync.Worker.Domain.Entities;

/// <summary>Append-only terminal sync failure history in <c>sync_error_logs</c>.</summary>
public class SyncErrorLog
{
    public long Id { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public int? UserId { get; set; }

    public Guid? JobId { get; set; }

    public string JobType { get; set; } = string.Empty;

    public int? AppId { get; set; }

    public string? Queue { get; set; }

    public int RetryCount { get; set; }

    public string ErrorMessage { get; set; } = string.Empty;

    public string? ExceptionType { get; set; }
}
