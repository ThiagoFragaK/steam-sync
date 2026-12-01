using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Users.Interfaces;

public interface IUsersGameRepository
{
    Task<UsersGame?> GetTrackedByUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UsersGame>> GetTrackedByUserAndGameIdsAsync(
        int userId,
        IReadOnlyCollection<int> gameIds,
        CancellationToken cancellationToken = default);

    Task<bool> AnyForUserAndGameAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    Task<UsersGame?> LockForUpdateSkipLockedAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    void Add(UsersGame usersGame);

    Task<int> CountOwnedAsync(int userId, CancellationToken cancellationToken = default);

    Task<int> CountCommunityVisibleAsync(int userId, CancellationToken cancellationToken = default);

    Task<int> CountSyncedWithStatsAsync(int userId, CancellationToken cancellationToken = default);

    Task<int> CountEligibleCrawlAsync(int userId, CancellationToken cancellationToken = default);

    Task<decimal?> GetAchievementPercentageAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UsersGameAchievementStatsRow>> GetAchievementStatsRowsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetOwnedSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetOwnedWithStatsSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetRemainingAchievementSyncSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetDirtyRefreshSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetNeverSyncedPlayedSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetCrawlSteamIdsAsync(
        int userId,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetEligibleRecentSteamIdsAsync(
        int userId,
        IReadOnlyCollection<string> recentSteamIds,
        CancellationToken cancellationToken = default);
}

public sealed class UsersGameAchievementStatsRow
{
    public DateTimeOffset? AchievementsSyncedAt { get; set; }
    public decimal AchievementsPercentage { get; set; }
    public bool AchievementSyncUnavailable { get; set; }
}
