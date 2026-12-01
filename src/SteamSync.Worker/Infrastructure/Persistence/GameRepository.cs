using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Games.Interfaces;
using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class GameRepository : IGameRepository
{
    private readonly WorkerDbContext _db;

    public GameRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public Task<Game?> GetBySteamIdAsync(string steamId, CancellationToken cancellationToken = default) =>
        _db.Games.AsNoTracking().FirstOrDefaultAsync(g => g.GameSteamId == steamId, cancellationToken);

    public Task<Game?> GetTrackedBySteamIdAsync(
        string steamId,
        CancellationToken cancellationToken = default) =>
        _db.Games.FirstOrDefaultAsync(g => g.GameSteamId == steamId, cancellationToken);

    public async Task<IReadOnlyList<Game>> GetTrackedBySteamIdsAsync(
        IReadOnlyCollection<string> steamIds,
        CancellationToken cancellationToken = default)
    {
        const int chunkSize = 500;
        var list = steamIds as IList<string> ?? steamIds.ToList();
        var result = new List<Game>();

        for (var i = 0; i < list.Count; i += chunkSize)
        {
            var chunk = list.Skip(i).Take(chunkSize).ToList();
            var rows = await _db.Games
                .Where(g => chunk.Contains(g.GameSteamId))
                .ToListAsync(cancellationToken);
            result.AddRange(rows);
        }

        return result;
    }

    public Task UpsertBySteamIdAsync(
        string steamAppId,
        string name,
        string? iconHash,
        bool? hasCommunityVisibleStats,
        CancellationToken cancellationToken = default) =>
        _db.Database.ExecuteSqlInterpolatedAsync($@"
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

    public async Task<IReadOnlyList<GlobalPercentBackfillRow>> GetGlobalPercentBackfillPageAsync(
        int afterId,
        int take,
        CancellationToken cancellationToken = default)
    {
        return await _db.Games
            .AsNoTracking()
            .Where(g => g.Id > afterId)
            .Where(g => g.Achievements.Any())
            .Where(g =>
                g.GlobalPercentSyncedAt == null
                || g.Achievements.Any(a => a.GlobalPercentage == null))
            .OrderBy(g => g.Id)
            .Select(g => new GlobalPercentBackfillRow
            {
                Id = g.Id,
                GameSteamId = g.GameSteamId
            })
            .Take(take)
            .ToListAsync(cancellationToken);
    }
}
