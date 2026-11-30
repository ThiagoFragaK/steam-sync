using SteamSync.Shared;
using SteamSync.Shared.Messages;
using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Enums;

namespace SteamSync.Worker.Application.Steam;

public class FirstSyncHandler
{
    private readonly ISteamSyncService _steamSyncService;
    private readonly ISyncRepository _syncRepository;
    private readonly ISyncJobPublisher _publisher;
    private readonly IUserRepository _users;
    private readonly IUsersGameRepository _usersGames;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<FirstSyncHandler> _logger;

    public FirstSyncHandler(
        ISteamSyncService steamSyncService,
        ISyncRepository syncRepository,
        ISyncJobPublisher publisher,
        IUserRepository users,
        IUsersGameRepository usersGames,
        IUnitOfWork unitOfWork,
        ILogger<FirstSyncHandler> logger)
    {
        _steamSyncService = steamSyncService;
        _syncRepository = syncRepository;
        _publisher = publisher;
        _users = users;
        _usersGames = usersGames;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }

    public async Task HandleAsync(int userId, string steamId, Guid jobId, CancellationToken cancellationToken = default)
    {
        steamId = await _steamSyncService.ResolveBoundSteamIdAsync(userId, steamId, cancellationToken);
        await _syncRepository.UpsertPendingAsync(userId, jobId, cancellationToken);
        await _syncRepository.MarkSyncingAsync(userId, jobId, totalGames: 0, cancellationToken);

        try
        {
            await _steamSyncService.SyncLibraryAsync(
                userId,
                steamId,
                LibrarySyncScope.Recent,
                maxStoreEnrich: 0,
                cancellationToken);

            var user = await _users.GetTrackedByIdAsync(userId, cancellationToken)
                ?? throw new InvalidOperationException($"User {userId} was not found.");

            if (user.Status is (int)StatusEnum.FirstSync or (int)StatusEnum.Active)
            {
                user.Status = (int)StatusEnum.Syncing;
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            var steamAppIds = await _usersGames.GetOwnedSteamIdsAsync(userId, cancellationToken);
            var appIds = SyncPipelineHelper.ParseSteamAppIds(steamAppIds);

            if (appIds.Count == 0)
            {
                await _syncRepository.SetPipelineStageAsync(userId, PipelineStage.FullLibrary, cancellationToken);
                await _syncRepository.ActivateUserAsync(userId, cancellationToken);
                await _publisher.PublishSyncLibraryAsync(
                    new SyncLibraryJob
                    {
                        JobId = Guid.NewGuid(),
                        UserId = userId,
                        SteamId = steamId
                    },
                    cancellationToken);

                _logger.LogInformation(
                    "FirstSync for user {UserId}: no recent games; user Active, published SyncLibrary",
                    userId);
                return;
            }

            await _syncRepository.StartPipelineWaveAsync(
                userId,
                jobId,
                PipelineStage.RecentAchievements,
                appIds.Count,
                cancellationToken);

            foreach (var chunk in SyncPipelineHelper.ChunkDistinctAppIds(appIds))
            {
                await _publisher.PublishGamesListSyncAsync(
                    new GamesListSyncJob
                    {
                        JobId = Guid.NewGuid(),
                        UserId = userId,
                        SteamId = steamId,
                        AppIds = chunk,
                        Priority = SyncJobPriorities.High
                    },
                    cancellationToken);
            }

            _logger.LogInformation(
                "FirstSync for user {UserId}: {GameCount} recent games; published GamesListSync chunks",
                userId,
                appIds.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FirstSync failed for user {UserId}; consumer will retry or mark failed", userId);
            throw;
        }
    }
}
