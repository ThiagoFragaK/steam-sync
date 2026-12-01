using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Users.Interfaces;

public interface IUsersAchievementRepository
{
    Task<IReadOnlyList<UsersAchievement>> GetTrackedByUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlySet<int>> GetUnlockedAchievementIdsAsync(
        int userId,
        int gameId,
        IReadOnlyCollection<int> achievementIds,
        CancellationToken cancellationToken = default);

    void Add(UsersAchievement usersAchievement);

    void Remove(UsersAchievement usersAchievement);
}
