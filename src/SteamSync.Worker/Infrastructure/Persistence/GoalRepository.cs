using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Domain.Enums;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class GoalRepository : IGoalRepository
{
    private readonly WorkerDbContext _db;

    public GoalRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public Task<Goal?> GetActiveForUpdateAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default) =>
        _db.Goals
            .Include(g => g.GoalAchievements)
            .FirstOrDefaultAsync(
                g => g.UserId == userId && g.GameId == gameId && g.Status == GoalStatus.Active,
                cancellationToken);

    public async Task<IReadOnlyList<string>> GetActiveGameSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Goals
            .AsNoTracking()
            .Where(g => g.UserId == userId && g.Status == GoalStatus.Active)
            .Select(g => g.Game.GameSteamId)
            .ToListAsync(cancellationToken);
    }
}
