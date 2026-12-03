using Microsoft.Extensions.Options;
using SteamSync.Shared.Messages;
using SteamSync.Worker.Application.Steam;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Infrastructure.Messaging.Interfaces;
using SteamSync.Worker.Infrastructure.Options;

namespace SteamSync.Worker.Infrastructure.Messaging;

public sealed class GamesListSyncConsumer : RetryingQueueConsumer<GamesListSyncJob>
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISyncJobPublisher _publisher;
    private readonly ILogger<GamesListSyncConsumer> _logger;

    public GamesListSyncConsumer(
        IRabbitMqConnectionFactory connectionFactory,
        IServiceScopeFactory scopeFactory,
        ISyncJobPublisher publisher,
        IOptions<SyncWorkerOptions> options,
        ILogger<GamesListSyncConsumer> logger)
        : base(connectionFactory, options, logger, SyncQueueNames.GamesListSync, prefetchCount: 10)
    {
        _scopeFactory = scopeFactory;
        _publisher = publisher;
        _logger = logger;
    }

    protected override bool IsValid(GamesListSyncJob job) =>
        job.UserId > 0 && !string.IsNullOrWhiteSpace(job.SteamId);

    protected override int GetRetryCount(GamesListSyncJob job) => job.RetryCount;

    protected override void IncrementRetryCount(GamesListSyncJob job) => job.RetryCount++;

    protected override Guid GetJobId(GamesListSyncJob job) => job.JobId;

    protected override async Task HandleJobAsync(GamesListSyncJob job, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<GamesListSyncHandler>();
        await handler.HandleAsync(job, cancellationToken);
    }

    protected override Task PublishRetryAsync(GamesListSyncJob job, CancellationToken cancellationToken) =>
        _publisher.PublishGamesListSyncAsync(job, cancellationToken);

    protected override Task PublishDeadLetterAsync(GamesListSyncJob job, CancellationToken cancellationToken) =>
        _publisher.PublishGamesListSyncDeadLetterAsync(job, cancellationToken);

    protected override async Task OnRetriesExhaustedAsync(
        GamesListSyncJob job,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var errorLogs = scope.ServiceProvider.GetRequiredService<ISyncErrorLogRepository>();

        try
        {
            await errorLogs.AppendAsync(
                new SyncErrorLogAppend(
                    JobType: SyncJobTypes.GamesListSync,
                    ErrorMessage: string.IsNullOrWhiteSpace(exception.Message)
                        ? "GamesListSync retries exhausted"
                        : exception.Message,
                    RetryCount: job.RetryCount,
                    UserId: job.UserId,
                    JobId: job.JobId,
                    Queue: SyncQueueNames.GamesListSync,
                    ExceptionType: exception.GetType().FullName),
                cancellationToken);
        }
        catch (Exception appendEx)
        {
            _logger.LogWarning(appendEx, "Failed to append sync error log for job {JobId}", job.JobId);
        }
    }
}
