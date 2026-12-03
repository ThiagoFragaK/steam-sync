using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Games.Interfaces;

public interface IGameRepository
{
    Task<Game?> GetBySteamIdAsync(string steamId, CancellationToken cancellationToken = default);

    Task<Game?> GetTrackedBySteamIdAsync(string steamId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Game>> GetTrackedBySteamIdsAsync(
        IReadOnlyCollection<string> steamIds,
        CancellationToken cancellationToken = default);

    Task UpsertBySteamIdAsync(
        string steamAppId,
        string name,
        string? iconHash,
        bool? hasCommunityVisibleStats,
        CancellationToken cancellationToken = default);
}
