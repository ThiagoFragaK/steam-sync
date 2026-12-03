using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence;

public sealed class SyncErrorLogRepository : ISyncErrorLogRepository
{
    private const int MaxErrorMessageLength = 2000;

    private readonly WorkerDbContext _db;

    public SyncErrorLogRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public async Task AppendAsync(SyncErrorLogAppend entry, CancellationToken cancellationToken = default)
    {
        var message = entry.ErrorMessage;
        if (message.Length > MaxErrorMessageLength)
        {
            message = message[..MaxErrorMessageLength];
        }

        _db.SyncErrorLogs.Add(new SyncErrorLog
        {
            CreatedAt = DateTimeOffset.UtcNow,
            UserId = entry.UserId,
            JobId = entry.JobId,
            JobType = entry.JobType,
            AppId = entry.AppId,
            Queue = entry.Queue,
            RetryCount = entry.RetryCount,
            ErrorMessage = message,
            ExceptionType = entry.ExceptionType is { Length: > 256 }
                ? entry.ExceptionType[..256]
                : entry.ExceptionType
        });

        await _db.SaveChangesAsync(cancellationToken);
    }
}
