using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using SteamSync.Shared.Messages;
using SteamSync.Worker.Application.Steam;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Infrastructure.Messaging.Interfaces;
using SteamSync.Worker.Infrastructure.Options;

namespace SteamSync.Worker.Infrastructure.Messaging;

public sealed class SyncLibraryConsumer : RetryingQueueConsumer<SyncLibraryJob>
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISyncJobPublisher _publisher;
    private readonly ILogger<SyncLibraryConsumer> _logger;

    public SyncLibraryConsumer(
        IRabbitMqConnectionFactory connectionFactory,
        IServiceScopeFactory scopeFactory,
        ISyncJobPublisher publisher,
        IOptions<SyncWorkerOptions> options,
        ILogger<SyncLibraryConsumer> logger)
        : base(connectionFactory, options, logger, SyncQueueNames.SyncLibrary, prefetchCount: 2)
    {
        _scopeFactory = scopeFactory;
        _publisher = publisher;
        _logger = logger;
    }

    protected override bool IsValid(SyncLibraryJob job) =>
        job.UserId > 0 && !string.IsNullOrWhiteSpace(job.SteamId);

    protected override int GetRetryCount(SyncLibraryJob job) => job.RetryCount;

    protected override void IncrementRetryCount(SyncLibraryJob job) => job.RetryCount++;

    protected override Guid GetJobId(SyncLibraryJob job) => job.JobId;

    protected override async Task HandleJobAsync(SyncLibraryJob job, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<SyncLibraryHandler>();
        await handler.HandleAsync(job, cancellationToken);
    }

    protected override Task PublishRetryAsync(SyncLibraryJob job, CancellationToken cancellationToken) =>
        _publisher.PublishSyncLibraryAsync(job, cancellationToken);

    protected override Task PublishDeadLetterAsync(SyncLibraryJob job, CancellationToken cancellationToken) =>
        _publisher.PublishSyncLibraryDeadLetterAsync(job, cancellationToken);

    protected override async Task OnRetriesExhaustedAsync(
        SyncLibraryJob job,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var syncRepository = scope.ServiceProvider.GetRequiredService<ISyncRepository>();
        var errorLogs = scope.ServiceProvider.GetRequiredService<ISyncErrorLogRepository>();

        var message = string.IsNullOrWhiteSpace(exception.Message)
            ? "SyncLibrary retries exhausted"
            : exception.Message;

        try
        {
            await syncRepository.MarkFailedAsync(job.UserId, message, cancellationToken);
        }
        catch (Exception markEx)
        {
            // Keep DLQ path alive even if status update fails.
            _logger.LogWarning(markEx, "Failed to mark SyncLibrary failed for job {JobId}", job.JobId);
        }

        try
        {
            await errorLogs.AppendAsync(
                new SyncErrorLogAppend(
                    JobType: SyncJobTypes.SyncLibrary,
                    ErrorMessage: message,
                    RetryCount: job.RetryCount,
                    UserId: job.UserId,
                    JobId: job.JobId,
                    Queue: SyncQueueNames.SyncLibrary,
                    ExceptionType: exception.GetType().FullName),
                cancellationToken);
        }
        catch (Exception appendEx)
        {
            _logger.LogWarning(appendEx, "Failed to append sync error log for job {JobId}", job.JobId);
        }
    }
}
