using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class UsersGameRepository : IUsersGameRepository
{
    private readonly WorkerDbContext _db;

    public UsersGameRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public Task<UsersGame?> GetTrackedByUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames.FirstOrDefaultAsync(
            ug => ug.UserId == userId && ug.GameId == gameId,
            cancellationToken);

    public async Task<IReadOnlyList<UsersGame>> GetTrackedByUserAndGameIdsAsync(
        int userId,
        IReadOnlyCollection<int> gameIds,
        CancellationToken cancellationToken = default)
    {
        if (gameIds.Count == 0)
        {
            return [];
        }

        const int chunkSize = 500;
        var list = gameIds as IList<int> ?? gameIds.ToList();
        var result = new List<UsersGame>();

        for (var i = 0; i < list.Count; i += chunkSize)
        {
            var chunk = list.Skip(i).Take(chunkSize).ToList();
            var rows = await _db.UsersGames
                .Where(ug => ug.UserId == userId && chunk.Contains(ug.GameId))
                .ToListAsync(cancellationToken);
            result.AddRange(rows);
        }

        return result;
    }

    public Task<bool> AnyForUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking()
            .AnyAsync(ug => ug.UserId == userId && ug.GameId == gameId, cancellationToken);

    public Task<UsersGame?> LockForUpdateSkipLockedAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames
            .FromSqlInterpolated($@"
                    SELECT * FROM users_games
                    WHERE ""UserId"" = {userId} AND ""GameId"" = {gameId}
                    FOR UPDATE SKIP LOCKED")
            .FirstOrDefaultAsync(cancellationToken);

    public void Add(UsersGame usersGame) => _db.UsersGames.Add(usersGame);

    public Task<int> CountOwnedAsync(int userId, CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking().CountAsync(ug => ug.UserId == userId, cancellationToken);

    public Task<int> CountCommunityVisibleAsync(
        int userId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking()
            .CountAsync(
                ug => ug.UserId == userId && ug.Game.HasCommunityVisibleStats == true,
                cancellationToken);

    public Task<int> CountSyncedWithStatsAsync(
        int userId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking()
            .CountAsync(
                ug => ug.UserId == userId
                    && ug.Game.HasCommunityVisibleStats == true
                    && ug.AchievementsSyncedAt != null
                    && !ug.AchievementSyncUnavailable,
                cancellationToken);

    public Task<int> CountEligibleCrawlAsync(
        int userId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames.AsNoTracking()
            .CountAsync(
                ug => ug.UserId == userId
                    && ug.AchievementsSyncedAt == null
                    && !ug.AchievementSyncUnavailable
                    && ug.Game.HasCommunityVisibleStats == true,
                cancellationToken);

    public Task<decimal?> GetAchievementPercentageAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default) =>
        _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.GameId == gameId)
            .Select(ug => (decimal?)ug.AchievementsPercentage)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<UsersGameAchievementStatsRow>> GetAchievementStatsRowsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => new UsersGameAchievementStatsRow
            {
                AchievementsSyncedAt = ug.AchievementsSyncedAt,
                AchievementsPercentage = ug.AchievementsPercentage,
                AchievementSyncUnavailable = ug.AchievementSyncUnavailable
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetOwnedSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.Game.GameSteamId != null)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetOwnedWithStatsSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetRemainingAchievementSyncSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.Game.HasCommunityVisibleStats == true
                && !ug.AchievementSyncUnavailable
                && (ug.AchievementsSyncedAt == null || ug.NeedsAchievementRefresh)
                && ug.Game.GameSteamId != null)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetDirtyRefreshSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.NeedsAchievementRefresh
                && !ug.AchievementSyncUnavailable
                && ug.Game.HasCommunityVisibleStats == true)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetNeverSyncedPlayedSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.AchievementsSyncedAt == null
                && !ug.AchievementSyncUnavailable
                && ug.PlaytimeMinutes > 0
                && ug.Game.HasCommunityVisibleStats == true)
            .OrderByDescending(ug => ug.PlaytimeMinutes)
            .Select(ug => ug.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetCrawlSteamIdsAsync(
        int userId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersGames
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
    }

    public async Task<IReadOnlyList<string>> GetEligibleRecentSteamIdsAsync(
        int userId,
        IReadOnlyCollection<string> recentSteamIds,
        CancellationToken cancellationToken = default)
    {
        if (recentSteamIds.Count == 0)
        {
            return [];
        }

        var recentList = recentSteamIds as IList<string> ?? recentSteamIds.ToList();
        return await _db.UsersGames
            .AsNoTracking()
            .Where(ug => ug.UserId == userId
                && ug.Game.GameSteamId != null
                && recentList.Contains(ug.Game.GameSteamId)
                && ug.Game.HasCommunityVisibleStats == true
                && !ug.AchievementSyncUnavailable)
            .Select(ug => ug.Game.GameSteamId!)
            .ToListAsync(cancellationToken);
    }
}
