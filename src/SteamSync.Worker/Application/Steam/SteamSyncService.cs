using SteamSync.Worker.Infrastructure.Persistence;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Domain.Enums;
using SteamSync.Worker.Domain.Interfaces;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Application.Common;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Application.Steam;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Infrastructure.Steam;
using SteamSync.Worker.Infrastructure.Steam.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SteamSync.Worker.Application.Steam;

public class SteamSyncService : ISteamSyncService
{
    private const int LibraryBatchSize = 250;

    private readonly WorkerDbContext _db;
    private readonly IAchievementFetcher _achievementFetcher;
    private readonly IGoalRefreshService _goals;
    private readonly IMemoryCache _cache;
    private readonly SyncWorkerOptions _options;
    private readonly ILogger<SteamSyncService> _logger;

    public SteamSyncService(
        WorkerDbContext db,
        IAchievementFetcher achievementFetcher,
        IGoalRefreshService goals,
        IMemoryCache cache,
        IOptions<SyncWorkerOptions> options,
        ILogger<SteamSyncService> logger)
    {
        _db = db;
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
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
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

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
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
            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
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
            var existingGames = await LoadGamesBySteamIdsAsync(steamIds, cancellationToken);
            var gamesBySteamId = existingGames.ToDictionary(g => g.GameSteamId, StringComparer.Ordinal);

            foreach (var input in batch)
            {
                var steamAppId = input.AppId.ToString();
                var iconHash = SteamMediaUrls.ToStorageHash(input.ImageUrl);
                var name = string.IsNullOrWhiteSpace(input.Name) ? steamAppId : input.Name.Trim();

                if (!gamesBySteamId.TryGetValue(steamAppId, out var game))
                {
                    await UpsertGameCatalogRowAsync(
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
                        var reloaded = await LoadGamesBySteamIdsAsync([steamAppId], cancellationToken);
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

            await _db.SaveChangesAsync(cancellationToken);

            var refreshed = await LoadGamesBySteamIdsAsync(
                batch.Select(i => i.AppId.ToString()).ToList(),
                cancellationToken);
            foreach (var game in refreshed)
            {
                gamesBySteamId[game.GameSteamId] = game;
                gameIdBySteamId[game.GameSteamId] = game.Id;
                hasStatsByGameId[game.Id] = game.HasCommunityVisibleStats == true;
            }

            _db.ChangeTracker.Clear();
        }

        for (var offset = 0; offset < inputs.Count; offset += LibraryBatchSize)
        {
            var batch = inputs.Skip(offset).Take(LibraryBatchSize).ToList();
            var gameIds = batch
                .Select(i => gameIdBySteamId[i.AppId.ToString()])
                .Distinct()
                .ToList();

            var existingUsersGames = await LoadUsersGamesByGameIdsAsync(userId, gameIds, cancellationToken);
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
                    _db.UsersGames.Add(usersGame);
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

            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
        }

        user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException($"User {userId} was not found.");
        user.Playtime2WeeksMinutes = playtime2Weeks;
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();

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
        var game = await _db.Games
            .FirstOrDefaultAsync(g => g.GameSteamId == steamAppId, cancellationToken);

        if (game is null || game.HasCommunityVisibleStats != true)
        {
            return false;
        }

        var usersGame = await _db.UsersGames
            .FirstOrDefaultAsync(ug => ug.UserId == userId && ug.GameId == game.Id, cancellationToken);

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
            await _db.SaveChangesAsync(cancellationToken);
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

        await _db.SaveChangesAsync(cancellationToken);
        await _goals.RefreshForGameAsync(userId, game.Id, cancellationToken);
        return true;
    }

    public Task SyncGameAchievementsAsync(
        int userId,
        string steamId,
        int appId,
        CancellationToken cancellationToken = default) =>
        SyncGameAchievementsAsync(userId, steamId, appId, null, null, cancellationToken);

    public async Task SyncGameAchievementsAsync(
        int userId,
        string steamId,
        int appId,
        GameSchema? prefetchedSchema,
        PlayerAchievementsResult? prefetchedPlayer,
        CancellationToken cancellationToken = default)
    {
        if (appId <= 0)
        {
            return;
        }

        steamId = await ResolveBoundSteamIdAsync(userId, steamId, cancellationToken);

        var steamAppId = appId.ToString();
        var game = await _db.Games
            .FirstOrDefaultAsync(g => g.GameSteamId == steamAppId, cancellationToken);

        if (game is null || game.HasCommunityVisibleStats != true)
        {
            _logger.LogDebug(
                "Skipping achievement sync for app {AppId}: game missing or no community stats",
                appId);
            return;
        }

        var usersGame = await _db.UsersGames
            .FirstOrDefaultAsync(ug => ug.UserId == userId && ug.GameId == game.Id, cancellationToken);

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
            && await _db.Achievements.AnyAsync(a => a.GameId == game.Id, cancellationToken);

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

            var existingCatalog = await _db.Achievements
                .Where(a => a.GameId == game.Id)
                .ToListAsync(cancellationToken);

            catalogByApiName = existingCatalog
                .ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);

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
                    _db.Achievements.Add(achievement);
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
            }

            game.SchemaSyncedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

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
            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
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
            var refreshedCatalog = await _db.Achievements
                .Where(a => a.GameId == game.Id)
                .Select(a => new { a.ApiName, a.Id })
                .ToListAsync(cancellationToken);
            achievementIdsByApiName = refreshedCatalog
                .ToDictionary(a => a.ApiName, a => a.Id, StringComparer.OrdinalIgnoreCase);
            totalAchievements = refreshedCatalog.Count;
        }

        var existingUnlocks = await _db.UsersAchievements
            .Where(ua => ua.UserId == userId && ua.GameId == game.Id)
            .ToListAsync(cancellationToken);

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
                _db.UsersAchievements.Add(usersAchievement);
            }

            usersAchievement.UnlockDate = playerRow.UnlockTimeUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(playerRow.UnlockTimeUnix).UtcDateTime
                : null;
        }

        foreach (var stale in existingUnlocks.Where(ua => !unlockedAchievementIds.Contains(ua.AchievementId)))
        {
            _db.UsersAchievements.Remove(stale);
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

        await _db.SaveChangesAsync(cancellationToken);
        await _goals.RefreshForGameAsync(userId, game.Id, cancellationToken);
        _db.ChangeTracker.Clear();

        _logger.LogInformation(
            "Synced achievements for user {UserId} app {AppId}: {Unlocked}/{Total}",
            userId,
            appId,
            unlockedCount,
            totalAchievements);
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
                _db.ChangeTracker.Clear();
            }
        }

        await RecomputeUserAchievementStatsAsync(userId, cancellationToken);
        _db.ChangeTracker.Clear();
    }

    public async Task RecomputeUserAchievementStatsAsync(int userId, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
        {
            return;
        }

        var statsRows = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => new
            {
                ug.AchievementsSyncedAt,
                ug.AchievementsPercentage,
                ug.AchievementSyncUnavailable
            })
            .ToListAsync(cancellationToken);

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

        await _db.SaveChangesAsync(cancellationToken);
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

        var goalAppIds = await _db.Goals
            .AsNoTracking()
            .Where(g => g.UserId == userId && g.Status == GoalStatus.Active)
            .Select(g => g.Game.GameSteamId)
            .ToListAsync(cancellationToken);
        AddRange(ParseAppIds(goalAppIds));

        AddRange(await GetRecentTwoWeeksAppIdsAsync(steamId, cancellationToken));

        var dirtySteamIds = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.NeedsAchievementRefresh
                && !ug.AchievementSyncUnavailable
                && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
        AddRange(ParseAppIds(dirtySteamIds));

        var neverSyncedPlayed = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.AchievementsSyncedAt == null
                && !ug.AchievementSyncUnavailable
                && ug.PlaytimeMinutes > 0
                && ug.Game.HasCommunityVisibleStats == true)
            .OrderByDescending(ug => ug.PlaytimeMinutes)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
        AddRange(ParseAppIds(neverSyncedPlayed));

        return ordered;
    }

    public async Task<IReadOnlyList<int>> GetCrawlCompletionAppIdsAsync(
        int userId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        var steamIds = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.AchievementsSyncedAt == null
                && !ug.AchievementSyncUnavailable
                && ug.Game.HasCommunityVisibleStats == true)
            .OrderByDescending(ug => ug.PlaytimeMinutes)
            .ThenBy(ug => ug.Id)
            .Skip(Math.Max(0, skip))
            .Take(Math.Max(1, take))
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);

        return ParseAppIds(steamIds);
    }

    public Task<int> CountEligibleCrawlGamesAsync(int userId, CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking()
            .CountAsync(
                ug => ug.UserId == userId
                    && ug.AchievementsSyncedAt == null
                    && !ug.AchievementSyncUnavailable
                    && ug.Game.HasCommunityVisibleStats == true,
                cancellationToken);

    private async Task<List<int>> GetAllOwnedWithStatsAppIdsAsync(int userId, CancellationToken cancellationToken)
    {
        var steamIds = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);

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
        var eligibleSteamIds = await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.Game.GameSteamId != null
                && recentSteamIds.Contains(ug.Game.GameSteamId)
                && ug.Game.HasCommunityVisibleStats == true
                && !ug.AchievementSyncUnavailable)
            .Select(ug => ug.Game.GameSteamId!)
            .ToListAsync(cancellationToken);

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

    private async Task<List<Game>> LoadGamesBySteamIdsAsync(
        IReadOnlyList<string> steamIds,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 500;
        var result = new List<Game>();
        for (var i = 0; i < steamIds.Count; i += chunkSize)
        {
            var chunk = steamIds.Skip(i).Take(chunkSize).ToList();
            var rows = await _db.Games
                .Where(g => chunk.Contains(g.GameSteamId))
                .ToListAsync(cancellationToken);
            result.AddRange(rows);
        }

        return result;
    }

    private async Task<List<UsersGame>> LoadUsersGamesByGameIdsAsync(
        int userId,
        IReadOnlyList<int> gameIds,
        CancellationToken cancellationToken)
    {
        const int chunkSize = 500;
        var result = new List<UsersGame>();
        for (var i = 0; i < gameIds.Count; i += chunkSize)
        {
            var chunk = gameIds.Skip(i).Take(chunkSize).ToList();
            var rows = await _db.UsersGames
                .Where(ug => ug.UserId == userId && chunk.Contains(ug.GameId))
                .ToListAsync(cancellationToken);
            result.AddRange(rows);
        }

        return result;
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

    private async Task UpsertGameCatalogRowAsync(
        string steamAppId,
        string name,
        string? iconHash,
        bool? hasCommunityVisibleStats,
        CancellationToken cancellationToken)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO games (""GameSteamId"", ""Name"", ""ImageUrl"", ""HasCommunityVisibleStats"")
VALUES ({steamAppId}, {name}, {iconHash}, {hasCommunityVisibleStats})
ON CONFLICT (""GameSteamId"") DO UPDATE SET
  ""Name"" = CASE
    WHEN EXCLUDED.""Name"" IS NOT NULL AND length(btrim(EXCLUDED.""Name"")) > 0 THEN EXCLUDED.""Name""
    ELSE games.""Name""
  END,
  ""ImageUrl"" = COALESCE(NULLIF(btrim(EXCLUDED.""ImageUrl""), ''), games.""ImageUrl""),
  ""HasCommunityVisibleStats"" = COALESCE(EXCLUDED.""HasCommunityVisibleStats"", games.""HasCommunityVisibleStats"")",
            cancellationToken);
    }

    private sealed record SyncGameInput(
        int AppId,
        string? Name,
        string? ImageUrl,
        int PlaytimeMinutes,
        long? LastPlayedUnix,
        bool? HasCommunityVisibleStats);
}
