using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class UsersAchievementRepository : IUsersAchievementRepository
{
    private readonly WorkerDbContext _db;

    public UsersAchievementRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<UsersAchievement>> GetTrackedByUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default)
    {
        return await _db.UsersAchievements
            .Where(ua => ua.UserId == userId && ua.GameId == gameId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<int>> GetUnlockedAchievementIdsAsync(
        int userId,
        int gameId,
        IReadOnlyCollection<int> achievementIds,
        CancellationToken cancellationToken = default)
    {
        if (achievementIds.Count == 0)
        {
            return new HashSet<int>();
        }

        var ids = await _db.UsersAchievements
            .AsNoTracking()
            .Where(ua =>
                ua.UserId == userId
                && ua.GameId == gameId
                && achievementIds.Contains(ua.AchievementId))
            .Select(ua => ua.AchievementId)
            .ToListAsync(cancellationToken);

        return ids.ToHashSet();
    }

    public void Add(UsersAchievement usersAchievement) =>
        _db.UsersAchievements.Add(usersAchievement);

    public void Remove(UsersAchievement usersAchievement) =>
        _db.UsersAchievements.Remove(usersAchievement);
}
