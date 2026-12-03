using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Achievements.Interfaces;

public interface IAchievementRepository
{
    Task<bool> AnyForGameAsync(int gameId, CancellationToken cancellationToken = default);

    Task<bool> AnyMissingGlobalPercentageAsync(int gameId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Achievement>> GetTrackedByGameIdAsync(
        int gameId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AchievementApiNameIdRow>> GetApiNameIdPairsAsync(
        int gameId,
        CancellationToken cancellationToken = default);

    void Add(Achievement achievement);
}

public sealed class AchievementApiNameIdRow
{
    public string ApiName { get; set; } = string.Empty;
    public int Id { get; set; }
}
