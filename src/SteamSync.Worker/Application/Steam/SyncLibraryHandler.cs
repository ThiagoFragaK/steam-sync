using Microsoft.Extensions.Options;
using SteamSync.Shared;
using SteamSync.Shared.Messages;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Infrastructure.Options;

namespace SteamSync.Worker.Application.Steam;

public class SyncLibraryHandler
{
    private readonly ISteamSyncService _steamSyncService;
    private readonly ISyncRepository _syncRepository;
    private readonly ISyncJobPublisher _publisher;
    private readonly IUsersGameRepository _usersGames;
    private readonly SyncWorkerOptions _options;
    private readonly ILogger<SyncLibraryHandler> _logger;

    public SyncLibraryHandler(
        ISteamSyncService steamSyncService,
        ISyncRepository syncRepository,
        ISyncJobPublisher publisher,
        IUsersGameRepository usersGames,
        IOptions<SyncWorkerOptions> options,
        ILogger<SyncLibraryHandler> logger)
    {
        _steamSyncService = steamSyncService;
        _syncRepository = syncRepository;
        _publisher = publisher;
        _usersGames = usersGames;
        _options = options.Value;
        _logger = logger;
    }

    public async Task HandleAsync(SyncLibraryJob job, CancellationToken cancellationToken = default)
    {
        var steamId = await _steamSyncService.ResolveBoundSteamIdAsync(job.UserId, job.SteamId, cancellationToken);
        await _syncRepository.SetPipelineStageAsync(job.UserId, PipelineStage.FullLibrary, cancellationToken);

        try
        {
            await _steamSyncService.SyncLibraryAsync(
                job.UserId,
                steamId,
                LibrarySyncScope.Full,
                maxStoreEnrich: _options.MaxStoreEnrichPerLibrarySync,
                cancellationToken);

            var steamAppIds = await _usersGames.GetRemainingAchievementSyncSteamIdsAsync(
                job.UserId,
                cancellationToken);

            var appIds = SyncPipelineHelper.ParseSteamAppIds(steamAppIds)
                .Distinct()
                .ToList();

            if (appIds.Count == 0)
            {
                await _syncRepository.ActivateUserAsync(job.UserId, cancellationToken);
                await _syncRepository.MarkCompleteAsync(
                    job.UserId,
                    wasFullSync: true,
                    gamesSynced: 0,
                    totalGames: 0,
                    cancellationToken);

                _logger.LogInformation(
                    "SyncLibrary for user {UserId}: no remaining achievements; user Active",
                    job.UserId);
                return;
            }

            await _syncRepository.StartPipelineWaveAsync(
                job.UserId,
                job.JobId,
                PipelineStage.FullAchievements,
                appIds.Count,
                cancellationToken);

            foreach (var chunk in SyncPipelineHelper.ChunkDistinctAppIds(appIds))
            {
                await _publisher.PublishGamesListSyncAsync(
                    new GamesListSyncJob
                    {
                        JobId = Guid.NewGuid(),
                        UserId = job.UserId,
                        SteamId = steamId,
                        AppIds = chunk,
                        Priority = SyncJobPriorities.Low
                    },
                    cancellationToken);
            }

            _logger.LogInformation(
                "SyncLibrary for user {UserId}: fanned out {Count} remaining achievement jobs",
                job.UserId,
                appIds.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SyncLibrary failed for user {UserId}; consumer will retry or mark failed", job.UserId);
            throw;
        }
    }
}
