using Microsoft.EntityFrameworkCore;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Domain.Enums;

namespace SteamSync.Worker.Infrastructure.Persistence;

public class UserRepository : IUserRepository
{
    private readonly WorkerDbContext _db;

    public UserRepository(WorkerDbContext db)
    {
        _db = db;
    }

    public Task<User?> GetByIdAsync(int userId, CancellationToken cancellationToken = default) =>
        _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

    public Task<User?> GetTrackedByIdAsync(int userId, CancellationToken cancellationToken = default) =>
        _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

    public async Task<IReadOnlyList<NightlySyncUserRow>> GetNightlyEligibleUsersAsync(
        CancellationToken cancellationToken = default)
    {
        return await _db.Users.AsNoTracking()
            .Where(u =>
                u.Status == (int)StatusEnum.Active
                || u.Status == (int)StatusEnum.FirstSync
                || u.Status == (int)StatusEnum.Syncing)
            .Where(u => u.SteamId != null)
            .Select(u => new NightlySyncUserRow
            {
                Id = u.Id,
                SteamId = u.SteamId!
            })
            .ToListAsync(cancellationToken);
    }
}
