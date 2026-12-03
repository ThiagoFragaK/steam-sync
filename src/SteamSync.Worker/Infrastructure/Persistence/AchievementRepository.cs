using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Achievements.Interfaces;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class AchievementRepository : IAchievementRepository
{
    private readonly WorkerDbContext _db;

    public AchievementRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public Task<bool> AnyForGameAsync(int gameId, CancellationToken cancellationToken = default) =>
        _db.Achievements.AnyAsync(a => a.GameId == gameId, cancellationToken);

    public Task<bool> AnyMissingGlobalPercentageAsync(int gameId, CancellationToken cancellationToken = default) =>
        _db.Achievements.AnyAsync(
            a => a.GameId == gameId && a.GlobalPercentage == null,
            cancellationToken);

    public async Task<IReadOnlyList<Achievement>> GetTrackedByGameIdAsync(
        int gameId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Achievements
            .Where(a => a.GameId == gameId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AchievementApiNameIdRow>> GetApiNameIdPairsAsync(
        int gameId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Achievements
            .Where(a => a.GameId == gameId)
            .Select(a => new AchievementApiNameIdRow
            {
                ApiName = a.ApiName,
                Id = a.Id
            })
            .ToListAsync(cancellationToken);
    }

    public void Add(Achievement achievement) => _db.Achievements.Add(achievement);
}
