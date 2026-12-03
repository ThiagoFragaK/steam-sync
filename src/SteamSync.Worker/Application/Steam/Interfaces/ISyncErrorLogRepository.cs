namespace SteamSync.Worker.Application.Steam.Interfaces;

public interface ISyncErrorLogRepository
{
    Task AppendAsync(SyncErrorLogAppend entry, CancellationToken cancellationToken = default);
}

public sealed record SyncErrorLogAppend(
    string JobType,
    string ErrorMessage,
    int RetryCount,
    int? UserId = null,
    Guid? JobId = null,
    int? AppId = null,
    string? Queue = null,
    string? ExceptionType = null);
