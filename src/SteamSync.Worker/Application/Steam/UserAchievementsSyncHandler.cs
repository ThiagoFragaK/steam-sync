using Microsoft.Extensions.Options;
using SteamSync.Shared;
using SteamSync.Shared.Messages;
using SteamSync.Worker.Application.Achievements.Interfaces;
using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Games.Interfaces;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Infrastructure.Steam.Models;

namespace SteamSync.Worker.Application.Steam;

public class UserAchievementsSyncHandler
{
    private readonly ISteamSyncService _steamSyncService;
    private readonly ISyncRepository _syncRepository;
    private readonly ISyncJobPublisher _publisher;
    private readonly IAchievementFetcher _achievementFetcher;
    private readonly IAchievementRepository _achievements;
    private readonly IGameRepository _games;
    private readonly IUsersGameRepository _usersGames;
    private readonly IUnitOfWork _unitOfWork;
    private readonly SyncWorkerOptions _options;
    private readonly ILogger<UserAchievementsSyncHandler> _logger;

    public UserAchievementsSyncHandler(
        ISteamSyncService steamSyncService,
        ISyncRepository syncRepository,
        ISyncJobPublisher publisher,
        IAchievementFetcher achievementFetcher,
        IAchievementRepository achievements,
        IGameRepository games,
        IUsersGameRepository usersGames,
        IUnitOfWork unitOfWork,
        IOptions<SyncWorkerOptions> options,
        ILogger<UserAchievementsSyncHandler> logger)
    {
        _steamSyncService = steamSyncService;
        _syncRepository = syncRepository;
        _publisher = publisher;
        _achievementFetcher = achievementFetcher;
        _achievements = achievements;
        _games = games;
        _usersGames = usersGames;
        _unitOfWork = unitOfWork;
        _options = options.Value;
        _logger = logger;
    }

    public async Task HandleAsync(UserAchievementsSyncJob job, CancellationToken cancellationToken = default)
    {
        var steamId = await _steamSyncService.ResolveBoundSteamIdAsync(job.UserId, job.SteamId, cancellationToken);
        var shouldCount = true;
        try
        {
            shouldCount = await SyncWithLockAsync(job.UserId, steamId, job.AppId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "UserAchievementsSync failed for user {UserId} app {AppId}; counting wave progress after retries",
                job.UserId,
                job.AppId);
            throw;
        }

        if (shouldCount)
        {
            await AfterGameHandledAsync(job.UserId, steamId, cancellationToken);
        }
    }

    /// <summary>Counts progress after a terminal failure (retries exhausted).</summary>
    public Task CountFailedAttemptAsync(int userId, string steamId, CancellationToken cancellationToken = default) =>
        AfterGameHandledAsync(userId, steamId, cancellationToken);

    /// <returns>True when this delivery should increment wave progress.</returns>
    private async Task<bool> SyncWithLockAsync(
        int userId,
        string steamId,
        int appId,
        CancellationToken cancellationToken)
    {
        if (appId <= 0)
        {
            return true;
        }

        var steamAppId = appId.ToString();
        var game = await _games.GetBySteamIdAsync(steamAppId, cancellationToken);

        if (game is null)
        {
            _logger.LogWarning("UserAchievementsSync skip app {AppId}: game missing from catalog", appId);
            return true;
        }

        var rowExists = await _usersGames.AnyForUserAndGameAsync(userId, game.Id, cancellationToken);

        // Fetch Steam outside any DB transaction so locks are not held across network I/O.
        GameSchema? schema = null;
        PlayerAchievementsResult? player = null;
        IReadOnlyList<GlobalAchievementPercentage>? globalPercentages = null;
        var allowGlobalPercentFetch = true;
        if (game.HasCommunityVisibleStats == true)
        {
            allowGlobalPercentFetch = false;
            schema = await _achievementFetcher.GetGameSchemaAsync(appId, cancellationToken);
            player = await _achievementFetcher.GetPlayerAchievementsAsync(steamId, appId, cancellationToken);
            _logger.LogWarning(
                "UserAchievementsSync Steam payloads for app {AppId}: schemaCount={SchemaCount}, playerSuccess={PlayerSuccess}, playerError={PlayerError}, playerCount={PlayerCount}",
                appId,
                schema?.Achievements?.Count ?? 0,
                player?.Success,
                player?.Error,
                player?.Achievements?.Count ?? 0);

            if (await NeedsGlobalPercentRefreshAsync(game, cancellationToken))
            {
                try
                {
                    globalPercentages = await _achievementFetcher.GetGlobalAchievementPercentagesAsync(
                        appId,
                        cancellationToken);
                    if (globalPercentages is null)
                    {
                        _logger.LogWarning(
                            "Global achievement percentages unavailable for app {AppId}; continuing achievement sync",
                            appId);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Global percentage prefetch failed for app {AppId}; continuing achievement sync",
                        appId);
                }
            }
        }
        else
        {
            _logger.LogWarning(
                "UserAchievementsSync app {AppId}: HasCommunityVisibleStats={HasStats}; skipping Steam fetch",
                appId,
                game.HasCommunityVisibleStats);
        }

        await using var tx = await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var usersGame = await _usersGames.LockForUpdateSkipLockedAsync(userId, game.Id, cancellationToken);

            if (usersGame is null)
            {
                await tx.CommitAsync(cancellationToken);
                if (rowExists)
                {
                    // Another worker holds the lock — they own wave progress for this game.
                    _logger.LogWarning(
                        "UserAchievementsSync skip app {AppId} user {UserId}: locked by another worker",
                        appId,
                        userId);
                    return false;
                }

                _logger.LogWarning(
                    "UserAchievementsSync skip app {AppId} user {UserId}: missing UsersGame row",
                    appId,
                    userId);
                return true;
            }

            if (IsAlreadySynced(usersGame))
            {
                _logger.LogWarning(
                    "UserAchievementsSync skip app {AppId} user {UserId}: already synced (SyncedAt={SyncedAt}, NeedsRefresh={NeedsRefresh}, Unavailable={Unavailable})",
                    appId,
                    userId,
                    usersGame.AchievementsSyncedAt,
                    usersGame.NeedsAchievementRefresh,
                    usersGame.AchievementSyncUnavailable);
                await tx.CommitAsync(cancellationToken);
                return true;
            }

            await _steamSyncService.SyncGameAchievementsAsync(
                userId,
                steamId,
                appId,
                schema,
                player,
                globalPercentages,
                allowGlobalPercentFetch,
                cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "UserAchievementsSync DB/sync failure for user {UserId} app {AppId}: {Message}",
                userId,
                appId,
                ex.Message);
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task AfterGameHandledAsync(int userId, string steamId, CancellationToken cancellationToken)
    {
        var status = await _syncRepository.GetAsync(userId, cancellationToken);
        if (status is null
            || (status.PipelineStage is not PipelineStage.RecentAchievements
                and not PipelineStage.FullAchievements))
        {
            _logger.LogDebug(
                "Skipping wave progress for user {UserId}: stage {Stage}",
                userId,
                status?.PipelineStage);
            return;
        }

        var progress = await _syncRepository.IncrementWaveProgressAsync(userId, cancellationToken);
        if (progress is null)
        {
            return;
        }

        if (progress.GamesSyncedCount < progress.TotalGamesCount)
        {
            return;
        }

        if (progress.PipelineStage == PipelineStage.RecentAchievements)
        {
            var advanced = await _syncRepository.TryAdvancePipelineStageAsync(
                userId,
                PipelineStage.RecentAchievements,
                PipelineStage.FullLibrary,
                cancellationToken);

            if (!advanced)
            {
                return;
            }

            await _steamSyncService.RecomputeUserAchievementStatsAsync(userId, cancellationToken);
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
                "Recent achievements wave complete for user {UserId}; user Active, published SyncLibrary",
                userId);
            return;
        }

        if (progress.PipelineStage == PipelineStage.FullAchievements)
        {
            var advanced = await _syncRepository.TryAdvancePipelineStageAsync(
                userId,
                PipelineStage.FullAchievements,
                PipelineStage.Done,
                cancellationToken);

            if (!advanced)
            {
                return;
            }

            await _steamSyncService.RecomputeUserAchievementStatsAsync(userId, cancellationToken);
            await _syncRepository.ActivateUserAsync(userId, cancellationToken);
            await _syncRepository.MarkCompleteAsync(
                userId,
                wasFullSync: true,
                gamesSynced: progress.GamesSyncedCount,
                totalGames: progress.TotalGamesCount,
                cancellationToken);

            _logger.LogInformation(
                "Full achievements wave complete for user {UserId}; user Active",
                userId);
        }
    }

    private async Task<bool> NeedsGlobalPercentRefreshAsync(Game game, CancellationToken cancellationToken)
    {
        var ttl = TimeSpan.FromDays(Math.Max(1, _options.GlobalPercentTtlDays));
        if (!game.GlobalPercentSyncedAt.HasValue
            || game.GlobalPercentSyncedAt.Value <= DateTimeOffset.UtcNow - ttl)
        {
            return true;
        }

        return await _achievements.AnyMissingGlobalPercentageAsync(game.Id, cancellationToken);
    }

    private static bool IsAlreadySynced(UsersGame usersGame) =>
        usersGame.AchievementSyncUnavailable
        || (usersGame.AchievementsSyncedAt is not null && !usersGame.NeedsAchievementRefresh);
}
