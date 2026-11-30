using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Goals.Interfaces;

public interface IGoalRepository
{
    Task<Goal?> GetActiveForUpdateAsync(
        int userId,
        int gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetActiveGameSteamIdsAsync(
        int userId,
        CancellationToken cancellationToken = default);
}
