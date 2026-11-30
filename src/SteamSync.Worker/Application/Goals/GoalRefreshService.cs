using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Domain.Enums;

namespace SteamSync.Worker.Application.Goals;

public class GoalRefreshService : IGoalRefreshService
{
    private readonly IGoalRepository _goals;
    private readonly IUsersAchievementRepository _usersAchievements;
    private readonly IUsersGameRepository _usersGames;
    private readonly IUserRepository _users;
    private readonly IUnitOfWork _unitOfWork;

    public GoalRefreshService(
        IGoalRepository goals,
        IUsersAchievementRepository usersAchievements,
        IUsersGameRepository usersGames,
        IUserRepository users,
        IUnitOfWork unitOfWork)
    {
        _goals = goals;
        _usersAchievements = usersAchievements;
        _usersGames = usersGames;
        _users = users;
        _unitOfWork = unitOfWork;
    }

    public async Task RefreshForGameAsync(int userId, int gameId, CancellationToken cancellationToken = default)
    {
        var goal = await _goals.GetActiveForUpdateAsync(userId, gameId, cancellationToken);

        if (goal is null)
        {
            return;
        }

        var currentPercent = await GetUserPercentageAsync(userId, gameId, cancellationToken);
        await RefreshGoalEntityAsync(goal, currentPercent, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private async Task RefreshGoalEntityAsync(Goal goal, decimal currentPercent, CancellationToken cancellationToken)
    {
        if (goal.Status != GoalStatus.Active)
        {
            return;
        }

        var achievementIds = goal.GoalAchievements.Select(ga => ga.AchievementId).ToList();
        HashSet<int> unlockedIds = [];
        if (achievementIds.Count > 0)
        {
            unlockedIds = (await _usersAchievements.GetUnlockedAchievementIdsAsync(
                    goal.UserId,
                    goal.GameId,
                    achievementIds,
                    cancellationToken))
                .ToHashSet();
        }

        foreach (var row in goal.GoalAchievements)
        {
            if (unlockedIds.Contains(row.AchievementId))
            {
                row.Status = GoalAchievementStatus.Completed;
            }
            else if (row.Status != GoalAchievementStatus.Completed)
            {
                row.Status = GoalAchievementStatus.Pending;
            }
        }

        var total = goal.GoalAchievements.Count;
        var missing = goal.GoalAchievements.Count(ga => ga.Status == GoalAchievementStatus.Pending);
        goal.AchievementsMissing = missing;

        var percentReached = currentPercent >= goal.PercentageGoal;
        var allAttachedDone = total > 0 && missing == 0;
        if (percentReached || allAttachedDone)
        {
            goal.Status = GoalStatus.Completed;
            goal.CompletedAt = DateTimeOffset.UtcNow;

            var user = await _users.GetTrackedByIdAsync(goal.UserId, cancellationToken);
            if (user is not null)
            {
                user.ShowGoals = true;
            }
        }
    }

    private async Task<decimal> GetUserPercentageAsync(int userId, int gameId, CancellationToken cancellationToken)
    {
        var percent = await _usersGames.GetAchievementPercentageAsync(userId, gameId, cancellationToken);
        return percent ?? 0m;
    }
}
