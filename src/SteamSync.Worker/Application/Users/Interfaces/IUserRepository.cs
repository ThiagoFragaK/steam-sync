using SteamSync.Worker.Domain.Entities;

namespace SteamSync.Worker.Application.Users.Interfaces;

public interface IUserRepository
{
    Task<User?> GetByIdAsync(int userId, CancellationToken cancellationToken = default);

    Task<User?> GetTrackedByIdAsync(int userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NightlySyncUserRow>> GetNightlyEligibleUsersAsync(
        CancellationToken cancellationToken = default);
}

public sealed class NightlySyncUserRow
{
    public int Id { get; set; }
    public string SteamId { get; set; } = string.Empty;
}
