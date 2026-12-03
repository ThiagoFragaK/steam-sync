using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Application.Achievements.Interfaces;
using SteamSync.Worker.Application.Common;
using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Games.Interfaces;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Infrastructure.Steam.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SteamSync.Worker.Application.Steam;

public class SteamSyncService : ISteamSyncService
{
    private const int LibraryBatchSize = 250;

    private readonly IUserRepository _users;
    private readonly IGameRepository _games;
    private readonly IUsersGameRepository _usersGames;
    private readonly IAchievementRepository _achievements;
    private readonly IUsersAchievementRepository _usersAchievements;
    private readonly IGoalRepository _goalsRepo;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAchievementFetcher _achievementFetcher;
    private readonly IGoalRefreshService _goals;
    private readonly IMemoryCache _cache;
    private readonly SyncWorkerOptions _options;
    private readonly ILogger<SteamSyncService> _logger;

    public SteamSyncService(
        IUserRepository users,
        IGameRepository games,
        IUsersGameRepository usersGames,
        IAchievementRepository achievements,
        IUsersAchievementRepository usersAchievements,
        IGoalRepository goalsRepo,
        IUnitOfWork unitOfWork,
        IAchievementFetcher achievementFetcher,
        IGoalRefreshService goals,
        IMemoryCache cache,
        IOptions<SyncWorkerOptions> options,
        ILogger<SteamSyncService> logger)
    {
        _users = users;
        _games = games;
        _usersGames = usersGames;
        _achievements = achievements;
        _usersAchievements = usersAchievements;
        _goalsRepo = goalsRepo;
        _unitOfWork = unitOfWork;
        _achievementFetcher = achievementFetcher;
        _goals = goals;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> ResolveBoundSteamIdAsync(
        int userId,
        string? claimedSteamId,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetByIdAsync(userId, cancellationToken)
            ?? throw new InvalidOperationException($"User {userId} was not found.");

        if (string.IsNullOrWhiteSpace(user.SteamId))
        {
            throw new InvalidOperationException($"User {userId} has no linked SteamId.");
        }

        if (!string.IsNullOrWhiteSpace(claimedSteamId))
        {
            EnsureSteamIdMatchesUser(user, claimedSteamId);
        }

        return user.SteamId.Trim();
    }

    public async Task SyncLibraryAsync(
        int userId,
        string steamId,
        LibrarySyncScope scope = LibrarySyncScope.Full,
        int maxStoreEnrich = 5,
        CancellationToken cancellationToken = default)
    {
        steamId = await ResolveBoundSteamIdAsync(userId, steamId, cancellationToken);

        var user = await _users.GetTrackedByIdAsync(userId, cancellationToken)
            ?? throw new InvalidOperationException($"User {userId} was not found.");

        var recentGames = await _achievementFetcher.GetRecentlyPlayedGamesAsync(steamId, cancellationToken);
        var byAppId = new Dictionary<int, SyncGameInput>();

        if (scope == LibrarySyncScope.Full)
        {
            var ownedGames = await _achievementFetcher.GetOwnedGamesAsync(steamId, cancellationToken: cancellationToken);
            foreach (var owned in ownedGames)
            {
                if (owned.AppId <= 0)
                {
                    continue;
                }

                byAppId[owned.AppId] = new SyncGameInput(
                    owned.AppId,
                    owned.Name,
                    owned.ImgIconUrl,
                    owned.PlaytimeForeverMinutes,
                    owned.LastPlayedUnix,
                    owned.HasCommunityVisibleStats);
            }
        }

        foreach (var recent in recentGames)
        {
            if (recent.AppId <= 0)
            {
                continue;
            }

            if (byAppId.TryGetValue(recent.AppId, out var existing))
            {
                byAppId[recent.AppId] = existing with
                {
                    Name = string.IsNullOrWhiteSpace(existing.Name) ? recent.Name : existing.Name,
                    ImageUrl = string.IsNullOrWhiteSpace(existing.ImageUrl) ? recent.ImgIconUrl : existing.ImageUrl,
                    PlaytimeMinutes = existing.PlaytimeMinutes > 0
                        ? existing.PlaytimeMinutes
                        : recent.PlaytimeForeverMinutes
                };
            }
            else
            {
                byAppId[recent.AppId] = new SyncGameInput(
                    recent.AppId,
                    recent.Name,
                    recent.ImgIconUrl,
                    recent.PlaytimeForeverMinutes,
                    null,
                    null);
            }
        }

        if (scope == LibrarySyncScope.Recent && byAppId.Count > 0)
        {
            var ownedRecent = await _achievementFetcher.GetOwnedGamesAsync(
                steamId,
                byAppId.Keys.ToList(),
                cancellationToken);
            foreach (var owned in ownedRecent)
            {
                if (!byAppId.TryGetValue(owned.AppId, out var existing))
                {
                    continue;
                }

                byAppId[owned.AppId] = existing with
                {
                    Name = string.IsNullOrWhiteSpace(existing.Name) ? owned.Name : existing.Name,
                    ImageUrl = string.IsNullOrWhiteSpace(existing.ImageUrl) ? owned.ImgIconUrl : existing.ImageUrl,
                    PlaytimeMinutes = owned.PlaytimeForeverMinutes > 0
                        ? owned.PlaytimeForeverMinutes
                        : existing.PlaytimeMinutes,
                    LastPlayedUnix = owned.LastPlayedUnix ?? existing.LastPlayedUnix,
                    HasCommunityVisibleStats = owned.HasCommunityVisibleStats
                };
            }
        }

        var playtime2Weeks = recentGames.Sum(g => g.Playtime2WeeksMinutes);

        if (byAppId.Count == 0)
        {
            user.Playtime2WeeksMinutes = playtime2Weeks;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            _unitOfWork.ClearChangeTracker();
            _cache.Remove(RecentGamesCacheKeys.ForSteamId(steamId));
            _logger.LogInformation(
                "Synced library ({Scope}) for user {UserId}: 0 games",
                scope,
                userId);
            return;
        }

        var inputs = byAppId.Values.ToList();
        var gameIdBySteamId = new Dictionary<string, int>(StringComparer.Ordinal);
        var hasStatsByGameId = new Dictionary<int, bool>();
        var storeEnrichBudget = Math.Max(0, maxStoreEnrich);

        for (var offset = 0; offset < inputs.Count; offset += LibraryBatchSize)
        {
            var batch = inputs.Skip(offset).Take(LibraryBatchSize).ToList();
            var steamIds = batch.Select(i => i.AppId.ToString()).ToList();
            var existingGames = await _games.GetTrackedBySteamIdsAsync(steamIds, cancellationToken);
            var gamesBySteamId = existingGames.ToDictionary(g => g.GameSteamId, StringComparer.Ordinal);

            foreach (var input in batch)
            {
                var steamAppId = input.AppId.ToString();
                var iconHash = SteamMediaUrls.ToStorageHash(input.ImageUrl);
                var name = string.IsNullOrWhiteSpace(input.Name) ? steamAppId : input.Name.Trim();

                if (!gamesBySteamId.TryGetValue(steamAppId, out var game))
                {
                    await _games.UpsertBySteamIdAsync(
                        steamAppId,
                        name,
                        iconHash,
                        input.HasCommunityVisibleStats,
                        cancellationToken);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(input.Name))
                    {
                        game.Name = input.Name.Trim();
                    }

                    if (!string.IsNullOrWhiteSpace(iconHash))
                    {
                        game.ImageUrl = iconHash;
                    }

                    if (input.HasCommunityVisibleStats.HasValue)
                    {
                        game.HasCommunityVisibleStats = input.HasCommunityVisibleStats;
                    }
                }

                if (storeEnrichBudget > 0)
                {
                    game ??= gamesBySteamId.GetValueOrDefault(steamAppId);
                    if (game is null)
                    {
                        var reloaded = await _games.GetTrackedBySteamIdsAsync([steamAppId], cancellationToken);
                        game = reloaded.FirstOrDefault();
                        if (game is not null)
                        {
                            gamesBySteamId[steamAppId] = game;
                        }
                    }

                    if (game is not null && NeedsStoreEnrichment(game))
                    {
                        await EnrichGameFromStoreIfNeededAsync(game, input.AppId, cancellationToken);
                        storeEnrichBudget--;
                    }
                }
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var refreshed = await _games.GetTrackedBySteamIdsAsync(
                batch.Select(i => i.AppId.ToString()).ToList(),
                cancellationToken);
            foreach (var game in refreshed)
            {
                gamesBySteamId[game.GameSteamId] = game;
                gameIdBySteamId[game.GameSteamId] = game.Id;
                hasStatsByGameId[game.Id] = game.HasCommunityVisibleStats == true;
            }

            _unitOfWork.ClearChangeTracker();
        }

        for (var offset = 0; offset < inputs.Count; offset += LibraryBatchSize)
        {
            var batch = inputs.Skip(offset).Take(LibraryBatchSize).ToList();
            var gameIds = batch
                .Select(i => gameIdBySteamId[i.AppId.ToString()])
                .Distinct()
                .ToList();

            var existingUsersGames = await _usersGames.GetTrackedByUserAndGameIdsAsync(
                userId,
                gameIds,
                cancellationToken);
            var usersGamesByGameId = existingUsersGames.ToDictionary(ug => ug.GameId);

            foreach (var input in batch)
            {
                var gameId = gameIdBySteamId[input.AppId.ToString()];
                var hasStats = hasStatsByGameId.GetValueOrDefault(gameId);

                if (!usersGamesByGameId.TryGetValue(gameId, out var usersGame))
                {
                    usersGame = new UsersGame
                    {
                        UserId = userId,
                        GameId = gameId,
                        AchievementsPercentage = 0,
                        NeedsAchievementRefresh = hasStats
                    };
                    _usersGames.Add(usersGame);
                    usersGamesByGameId[gameId] = usersGame;
                }
                else
                {
                    var playtimeChanged = usersGame.PlaytimeMinutes != input.PlaytimeMinutes;
                    var lastPlayedChanged = input.LastPlayedUnix.HasValue
                        && usersGame.LastPlayedUnix != input.LastPlayedUnix;

                    if ((playtimeChanged || lastPlayedChanged) && hasStats)
                    {
                        usersGame.NeedsAchievementRefresh = true;
                    }
                }

                usersGame.PlaytimeMinutes = input.PlaytimeMinutes;
                if (input.LastPlayedUnix.HasValue)
                {
                    usersGame.LastPlayedUnix = input.LastPlayedUnix;
                }
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);
            _unitOfWork.ClearChangeTracker();
        }

        user = await _users.GetTrackedByIdAsync(userId, cancellationToken)
            ?? throw new InvalidOperationException($"User {userId} was not found.");
        user.Playtime2WeeksMinutes = playtime2Weeks;
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        _unitOfWork.ClearChangeTracker();

        _cache.Remove(RecentGamesCacheKeys.ForSteamId(steamId));

        _logger.LogInformation(
            "Synced library ({Scope}) for user {UserId}: {GameCount} games, Playtime2WeeksMinutes={Playtime2Weeks}",
            scope,
            userId,
            byAppId.Count,
            playtime2Weeks);
    }

    public async Task<bool> SyncGameCompletionPercentageAsync(
        int userId,
        string steamId,
        int appId,
        CancellationToken cancellationToken = default)
    {
        if (appId <= 0)
        {
            return false;
        }

        steamId = await ResolveBoundSteamIdAsync(userId, steamId, cancellationToken);

        var steamAppId = appId.ToString();
        var game = await _games.GetTrackedBySteamIdAsync(steamAppId, cancellationToken);

        if (game is null || game.HasCommunityVisibleStats != true)
        {
            return false;
        }

        var usersGame = await _usersGames.GetTrackedByUserAndGameAsync(userId, game.Id, cancellationToken);

        if (usersGame is null)
        {
            return false;
        }

        var playerResult = await _achievementFetcher.GetPlayerAchievementsAsync(steamId, appId, cancellationToken);
        if (playerResult is null || !playerResult.Success)
        {
            _logger.LogWarning(
                "Player achievements unavailable for completion % user {UserId} app {AppId}: {Error}",
                userId,
                appId,
                playerResult?.Error);
            usersGame.AchievementSyncUnavailable = true;
            usersGame.NeedsAchievementRefresh = false;
            usersGame.AchievementsSyncedAt = DateTimeOffset.UtcNow;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return false;
        }

        var total = playerResult.Achievements.Count;
        var unlocked = playerResult.Achievements.Count(a => a.Achieved == 1);
        usersGame.AchievementsPercentage = total == 0
            ? 0
            : (decimal)Math.Round(unlocked / (double)total * 100, 2);
        usersGame.AchievementsSyncedAt = DateTimeOffset.UtcNow;
        usersGame.NeedsAchievementRefresh = false;
        usersGame.AchievementSyncUnavailable = false;

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _goals.RefreshForGameAsync(userId, game.Id, cancellationToken);
        return true;
    }

    public Task SyncGameAchievementsAsync(
        int userId,
        string steamId,
        int appId,
        CancellationToken cancellationToken = default) =>
        SyncGameAchievementsAsync(
            userId,
            steamId,
            appId,
            prefetchedSchema: null,
            prefetchedPlayer: null,
            prefetchedGlobalPercentages: null,
            allowGlobalPercentFetch: true,
            cancellationToken);

    public async Task SyncGameAchievementsAsync(
        int userId,
        string steamId,
        int appId,
        GameSchema? prefetchedSchema,
        PlayerAchievementsResult? prefetchedPlayer,
        IReadOnlyList<GlobalAchievementPercentage>? prefetchedGlobalPercentages = null,
        bool allowGlobalPercentFetch = true,
        CancellationToken cancellationToken = default)
    {
        if (appId <= 0)
        {
            return;
        }

        steamId = await ResolveBoundSteamIdAsync(userId, steamId, cancellationToken);

        var steamAppId = appId.ToString();
        var game = await _games.GetTrackedBySteamIdAsync(steamAppId, cancellationToken);

        if (game is null || game.HasCommunityVisibleStats != true)
        {
            _logger.LogDebug(
                "Skipping achievement sync for app {AppId}: game missing or no community stats",
                appId);
            return;
        }

        var usersGame = await _usersGames.GetTrackedByUserAndGameAsync(userId, game.Id, cancellationToken);

        if (usersGame is null)
        {
            _logger.LogDebug(
                "Skipping achievement sync for app {AppId}: no UsersGame for user {UserId}",
                appId,
                userId);
            return;
        }

        var schemaTtl = TimeSpan.FromDays(Math.Max(1, _options.SchemaTtlDays));
        var schemaFresh = game.SchemaSyncedAt.HasValue
            && game.SchemaSyncedAt.Value > DateTimeOffset.UtcNow - schemaTtl
            && await _achievements.AnyForGameAsync(game.Id, cancellationToken);

        Dictionary<string, Achievement>? catalogByApiName = null;

        if (!schemaFresh)
        {
            var schema = prefetchedSchema
                ?? await _achievementFetcher.GetGameSchemaAsync(appId, cancellationToken);
            var schemaAchievements = (schema?.Achievements ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(a.Name))
                .GroupBy(a => a.Name!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var existingCatalog = await _achievements.GetTrackedByGameIdAsync(game.Id, cancellationToken);

            catalogByApiName = existingCatalog
                .ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);

            var oversizedIcons = 0;
            foreach (var schemaRow in schemaAchievements)
            {
                var apiName = schemaRow.Name!.Trim();
                if (apiName.Length == 0)
                {
                    continue;
                }

                if (!catalogByApiName.TryGetValue(apiName, out var achievement))
                {
                    achievement = new Achievement
                    {
                        GameId = game.Id,
                        ApiName = apiName
                    };
                    _achievements.Add(achievement);
                    catalogByApiName[apiName] = achievement;
                }

                achievement.Name = string.IsNullOrWhiteSpace(schemaRow.DisplayName)
                    ? apiName
                    : schemaRow.DisplayName.Trim();
                achievement.Description = schemaRow.Hidden == 1 && string.IsNullOrWhiteSpace(schemaRow.Description)
                    ? null
                    : schemaRow.Description;
                achievement.ImageUrlLock = SteamMediaUrls.ToStorageHash(schemaRow.IconGray);
                achievement.ImageUrlUnlock = SteamMediaUrls.ToStorageHash(schemaRow.Icon);

                var lockLen = achievement.ImageUrlLock?.Length ?? 0;
                var unlockLen = achievement.ImageUrlUnlock?.Length ?? 0;
                if (lockLen > SteamMediaUrls.MaxStorageHashLength
                    || unlockLen > SteamMediaUrls.MaxStorageHashLength)
                {
                    oversizedIcons++;
                    if (oversizedIcons <= 3)
                    {
                        _logger.LogWarning(
                            "Schema icon stem too long for app {AppId} apiName={ApiName}: lockLen={LockLen} unlockLen={UnlockLen} lock='{Lock}' unlock='{Unlock}' rawIcon='{RawIcon}' rawGray='{RawGray}'",
                            appId,
                            apiName,
                            lockLen,
                            unlockLen,
                            achievement.ImageUrlLock,
                            achievement.ImageUrlUnlock,
                            schemaRow.Icon,
                            schemaRow.IconGray);
                    }
                }
            }

            _logger.LogWarning(
                "Persisting schema for app {AppId}: schemaRows={SchemaRows}, catalogSize={CatalogSize}, oversizedIcons={OversizedIcons}",
                appId,
                schemaAchievements.Count,
                catalogByApiName.Count,
                oversizedIcons);

            game.SchemaSyncedAt = DateTimeOffset.UtcNow;
            try
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed saving achievement catalog for app {AppId} ({Count} rows, {Oversized} oversized icons): {Message}",
                    appId,
                    catalogByApiName.Count,
                    oversizedIcons,
                    ex.Message);
                throw;
            }
        }

        await TryApplyGlobalPercentagesAsync(
            game,
            appId,
            catalogByApiName,
            prefetchedGlobalPercentages,
            allowGlobalPercentFetch,
            cancellationToken);

        var playerResult = prefetchedPlayer
            ?? await _achievementFetcher.GetPlayerAchievementsAsync(steamId, appId, cancellationToken);
        if (playerResult is null || !playerResult.Success)
        {
            _logger.LogWarning(
                "Player achievements unavailable for user {UserId} app {AppId}: {Error}",
                userId,
                appId,
                playerResult?.Error);
            usersGame.AchievementSyncUnavailable = true;
            usersGame.NeedsAchievementRefresh = false;
            usersGame.AchievementsSyncedAt = DateTimeOffset.UtcNow;
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            _unitOfWork.ClearChangeTracker();
            return;
        }

        var unlockedApiNames = playerResult.Achievements
            .Where(a => a.Achieved == 1 && !string.IsNullOrWhiteSpace(a.ApiName))
            .ToDictionary(a => a.ApiName!, a => a, StringComparer.OrdinalIgnoreCase);

        Dictionary<string, int> achievementIdsByApiName;
        int totalAchievements;
        if (catalogByApiName is not null)
        {
            achievementIdsByApiName = catalogByApiName
                .ToDictionary(kv => kv.Key, kv => kv.Value.Id, StringComparer.OrdinalIgnoreCase);
            totalAchievements = catalogByApiName.Count;
        }
        else
        {
            var refreshedCatalog = await _achievements.GetApiNameIdPairsAsync(game.Id, cancellationToken);
            achievementIdsByApiName = refreshedCatalog
                .ToDictionary(a => a.ApiName, a => a.Id, StringComparer.OrdinalIgnoreCase);
            totalAchievements = refreshedCatalog.Count;
        }

        var existingUnlocks = await _usersAchievements.GetTrackedByUserAndGameAsync(
            userId,
            game.Id,
            cancellationToken);

        var unlocksByAchievementId = existingUnlocks.ToDictionary(ua => ua.AchievementId);
        var unlockedAchievementIds = new HashSet<int>();

        foreach (var (apiName, playerRow) in unlockedApiNames)
        {
            if (!achievementIdsByApiName.TryGetValue(apiName, out var achievementId))
            {
                continue;
            }

            unlockedAchievementIds.Add(achievementId);

            if (!unlocksByAchievementId.TryGetValue(achievementId, out var usersAchievement))
            {
                usersAchievement = new UsersAchievement
                {
                    UserId = userId,
                    GameId = game.Id,
                    AchievementId = achievementId
                };
                _usersAchievements.Add(usersAchievement);
            }

            usersAchievement.UnlockDate = playerRow.UnlockTimeUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(playerRow.UnlockTimeUnix).UtcDateTime
                : null;
        }

        foreach (var stale in existingUnlocks.Where(ua => !unlockedAchievementIds.Contains(ua.AchievementId)))
        {
            _usersAchievements.Remove(stale);
        }

        if (totalAchievements == 0)
        {
            totalAchievements = playerResult.Achievements.Count;
        }

        var unlockedCount = unlockedAchievementIds.Count > 0
            ? unlockedAchievementIds.Count
            : playerResult.Achievements.Count(a => a.Achieved == 1);

        usersGame.AchievementsPercentage = totalAchievements == 0
            ? 0
            : (decimal)Math.Round(unlockedCount / (double)totalAchievements * 100, 2);
        usersGame.AchievementsSyncedAt = DateTimeOffset.UtcNow;
        usersGame.NeedsAchievementRefresh = false;
        usersGame.AchievementSyncUnavailable = false;

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await _goals.RefreshForGameAsync(userId, game.Id, cancellationToken);
        _unitOfWork.ClearChangeTracker();

        _logger.LogInformation(
            "Synced achievements for user {UserId} app {AppId}: {Unlocked}/{Total}",
            userId,
            appId,
            unlockedCount,
            totalAchievements);
    }

    private bool IsGlobalPercentFresh(DateTimeOffset? syncedAt)
    {
        if (!syncedAt.HasValue)
        {
            return false;
        }

        var ttl = TimeSpan.FromDays(Math.Max(1, _options.GlobalPercentTtlDays));
        return syncedAt.Value > DateTimeOffset.UtcNow - ttl;
    }

    private async Task TryApplyGlobalPercentagesAsync(
        Game game,
        int appId,
        Dictionary<string, Achievement>? catalogByApiName,
        IReadOnlyList<GlobalAchievementPercentage>? prefetchedGlobalPercentages,
        bool allowGlobalPercentFetch,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<GlobalAchievementPercentage>? percentages = prefetchedGlobalPercentages;

        if (percentages is null)
        {
            if (!allowGlobalPercentFetch)
            {
                return;
            }

            var ttlFresh = IsGlobalPercentFresh(game.GlobalPercentSyncedAt);
            if (ttlFresh
                && !await _achievements.AnyMissingGlobalPercentageAsync(game.Id, cancellationToken))
            {
                return;
            }

            try
            {
                percentages = await _achievementFetcher.GetGlobalAchievementPercentagesAsync(
                    appId,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Global percentage sync failed for app {AppId}; continuing achievement sync",
                    appId);
                return;
            }

            if (percentages is null)
            {
                _logger.LogWarning(
                    "Global achievement percentages unavailable for app {AppId}; continuing achievement sync",
                    appId);
                return;
            }
        }

        IReadOnlyList<Achievement> catalog;
        if (catalogByApiName is not null)
        {
            catalog = catalogByApiName.Values.ToList();
        }
        else
        {
            catalog = await _achievements.GetTrackedByGameIdAsync(game.Id, cancellationToken);
        }

        if (catalog.Count == 0)
        {
            game.GlobalPercentSyncedAt = DateTimeOffset.UtcNow;
            return;
        }

        var byName = percentages
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Percent, StringComparer.OrdinalIgnoreCase);

        var updated = 0;
        foreach (var achievement in catalog)
        {
            if (string.IsNullOrWhiteSpace(achievement.ApiName)
                || !byName.TryGetValue(achievement.ApiName, out var percent))
            {
                continue;
            }

            achievement.GlobalPercentage = RoundGlobalPercentage(percent);
            updated++;
        }

        game.GlobalPercentSyncedAt = DateTimeOffset.UtcNow;

        _logger.LogInformation(
            "Updated global percentages for app {AppId}: {Updated}/{Catalog}",
            appId,
            updated,
            catalog.Count);
    }

    private static decimal RoundGlobalPercentage(decimal percent)
    {
        var rounded = Math.Round(percent, 2, MidpointRounding.AwayFromZero);
        if (rounded < 0m)
        {
            return 0m;
        }

        if (rounded > 999.99m)
        {
            return 999.99m;
        }

        return rounded;
    }

    public async Task SyncAchievementsForUserAsync(
        int userId,
        string steamId,
        AchievementSyncScope scope,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<int> appIds = scope switch
        {
            AchievementSyncScope.AllOwnedWithStats => await GetAllOwnedWithStatsAppIdsAsync(userId, cancellationToken),
            AchievementSyncScope.RecentTwoWeeks => await GetRecentTwoWeeksAppIdsAsync(steamId, cancellationToken),
            _ => Array.Empty<int>()
        };

        foreach (var appId in appIds)
        {
            try
            {
                await SyncGameCompletionPercentageAsync(userId, steamId, appId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Achievement sync failed for user {UserId} app {AppId}", userId, appId);
            }
            finally
            {
                _unitOfWork.ClearChangeTracker();
            }
        }

        await RecomputeUserAchievementStatsAsync(userId, cancellationToken);
        _unitOfWork.ClearChangeTracker();
    }

    public async Task RecomputeUserAchievementStatsAsync(int userId, CancellationToken cancellationToken = default)
    {
        var user = await _users.GetTrackedByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return;
        }

        var statsRows = await _usersGames.GetAchievementStatsRowsAsync(userId, cancellationToken);

        var ownedWithStats = statsRows.Count;
        var synced = statsRows.Count(r => r.AchievementsSyncedAt != null && !r.AchievementSyncUnavailable);

        user.AchievementSyncCoverage = ownedWithStats == 0
            ? 0
            : (decimal)Math.Round(synced / (double)ownedWithStats * 100, 2);

        user.AvgPercentage = synced == 0
            ? 0
            : Math.Round(
                statsRows
                    .Where(r => r.AchievementsSyncedAt != null && !r.AchievementSyncUnavailable)
                    .Average(r => r.AchievementsPercentage),
                2);

        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<int>> GetPriorityCompletionAppIdsAsync(
        int userId,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        var ordered = new List<int>();
        var seen = new HashSet<int>();

        void AddRange(IEnumerable<int> ids)
        {
            foreach (var id in ids)
            {
                if (id > 0 && seen.Add(id))
                {
                    ordered.Add(id);
                }
            }
        }

        var goalAppIds = await _goalsRepo.GetActiveGameSteamIdsAsync(userId, cancellationToken);
        AddRange(ParseAppIds(goalAppIds));

        AddRange(await GetRecentTwoWeeksAppIdsAsync(steamId, cancellationToken));

        var dirtySteamIds = await _usersGames.GetDirtyRefreshSteamIdsAsync(userId, cancellationToken);
        AddRange(ParseAppIds(dirtySteamIds));

        var neverSyncedPlayed = await _usersGames.GetNeverSyncedPlayedSteamIdsAsync(userId, cancellationToken);
        AddRange(ParseAppIds(neverSyncedPlayed));

        return ordered;
    }

    public async Task<IReadOnlyList<int>> GetCrawlCompletionAppIdsAsync(
        int userId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        var steamIds = await _usersGames.GetCrawlSteamIdsAsync(userId, skip, take, cancellationToken);
        return ParseAppIds(steamIds);
    }

    public Task<int> CountEligibleCrawlGamesAsync(int userId, CancellationToken cancellationToken = default) =>
        _usersGames.CountEligibleCrawlAsync(userId, cancellationToken);

    private async Task<List<int>> GetAllOwnedWithStatsAppIdsAsync(int userId, CancellationToken cancellationToken)
    {
        var steamIds = await _usersGames.GetOwnedWithStatsSteamIdsAsync(userId, cancellationToken);
        return ParseAppIds(steamIds.Where(id => id is not null).Select(id => id!)).ToList();
    }

    public async Task<IReadOnlyList<int>> GetRecentAchievementSyncAppIdsAsync(
        int userId,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        var recentAppIds = await GetRecentTwoWeeksAppIdsAsync(steamId, cancellationToken);
        if (recentAppIds.Count == 0)
        {
            return [];
        }

        var recentSteamIds = recentAppIds.Select(id => id.ToString()).ToList();
        var eligibleSteamIds = await _usersGames.GetEligibleRecentSteamIdsAsync(
            userId,
            recentSteamIds,
            cancellationToken);

        return ParseAppIds(eligibleSteamIds).Distinct().ToList();
    }

    private async Task<List<int>> GetRecentTwoWeeksAppIdsAsync(string steamId, CancellationToken cancellationToken)
    {
        var recent = await _achievementFetcher.GetRecentlyPlayedGamesAsync(steamId, cancellationToken);
        return recent
            .Where(g => g.AppId > 0 && g.Playtime2WeeksMinutes > 0)
            .Select(g => g.AppId)
            .Distinct()
            .ToList();
    }

    private static List<int> ParseAppIds(IEnumerable<string> steamIds)
    {
        var appIds = new List<int>();
        foreach (var id in steamIds)
        {
            if (int.TryParse(id, out var appId) && appId > 0)
            {
                appIds.Add(appId);
            }
        }

        return appIds;
    }

    private static bool NeedsStoreEnrichment(Game game) =>
        string.IsNullOrWhiteSpace(game.Developers)
        || string.IsNullOrWhiteSpace(game.Publishers);

    private async Task EnrichGameFromStoreIfNeededAsync(
        Game game,
        int appId,
        CancellationToken cancellationToken)
    {
        var needsDevelopers = string.IsNullOrWhiteSpace(game.Developers);
        var needsPublishers = string.IsNullOrWhiteSpace(game.Publishers);
        var nameIsPlaceholder = string.IsNullOrWhiteSpace(game.Name)
            || string.Equals(game.Name, game.GameSteamId, StringComparison.Ordinal);
        if (!needsDevelopers && !needsPublishers && !nameIsPlaceholder)
        {
            return;
        }

        try
        {
            var store = await _achievementFetcher.GetStoreGameDetailsAsync(appId, cancellationToken);
            if (store is null)
            {
                _logger.LogWarning(
                    "Store enrichment skipped for app {AppId}: appdetails returned null",
                    appId);
                return;
            }

            // Header images are reconstructed from GameSteamId at read time — do not persist CDN URLs.
            game.HeaderImageUrl = null;

            if (needsDevelopers && store.Developers.Count > 0)
            {
                game.Developers = string.Join(", ", store.Developers.Where(s => !string.IsNullOrWhiteSpace(s)));
            }

            if (needsPublishers && store.Publishers.Count > 0)
            {
                game.Publishers = string.Join(", ", store.Publishers.Where(s => !string.IsNullOrWhiteSpace(s)));
            }

            if (nameIsPlaceholder && !string.IsNullOrWhiteSpace(store.Name))
            {
                game.Name = store.Name.Trim();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Store enrichment failed for app {AppId}", appId);
        }
    }

    internal static void EnsureSteamIdMatchesUser(User user, string steamId)
    {
        if (string.IsNullOrWhiteSpace(user.SteamId)
            || !string.Equals(user.SteamId.Trim(), steamId.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"SteamId mismatch for user {user.Id}: job SteamId does not match the account SteamId.");
        }
    }

    private sealed record SyncGameInput(
        int AppId,
        string? Name,
        string? ImageUrl,
        int PlaytimeMinutes,
        long? LastPlayedUnix,
        bool? HasCommunityVisibleStats);
}
