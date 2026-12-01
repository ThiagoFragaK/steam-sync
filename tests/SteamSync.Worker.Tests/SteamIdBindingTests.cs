using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SteamSync.Worker.Application.Achievements.Interfaces;
using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Games.Interfaces;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Application.Steam;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Domain.Entities;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Infrastructure.Persistence;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace SteamSync.Worker.Tests;

public class SteamIdBindingTests
{
    [Fact]
    public void EnsureSteamIdMatchesUser_rejects_mismatched_ids()
    {
        var user = new User { Id = 1, SteamId = "76561198000000001", Email = "a@b.com", Password = "x" };
        Assert.Throws<InvalidOperationException>(() =>
            SteamSyncService.EnsureSteamIdMatchesUser(user, "76561198000000099"));
    }

    [Fact]
    public async Task SyncLibraryAsync_does_not_call_steam_when_steamId_mismatches()
    {
        await using var harness = await CreateHarnessAsync(new User
        {
            Id = 1,
            Email = "a@b.com",
            Password = "x",
            SteamId = "76561198000000001"
        });

        var fetcher = new Mock<IAchievementFetcher>(MockBehavior.Strict);
        var service = CreateService(harness, fetcher.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SyncLibraryAsync(1, "76561198000000099"));

        fetcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SyncGameAchievementsAsync_does_not_call_steam_when_steamId_mismatches()
    {
        await using var harness = await CreateHarnessAsync(new User
        {
            Id = 1,
            Email = "a@b.com",
            Password = "x",
            SteamId = "76561198000000001"
        });

        var fetcher = new Mock<IAchievementFetcher>(MockBehavior.Strict);
        var service = CreateService(harness, fetcher.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SyncGameAchievementsAsync(1, "76561198000000099", 570));

        fetcher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ResolveBoundSteamIdAsync_returns_account_steam_id_when_claim_matches()
    {
        await using var harness = await CreateHarnessAsync(new User
        {
            Id = 2,
            Email = "b@b.com",
            Password = "x",
            SteamId = "76561198000000002"
        });

        var service = CreateService(harness, Mock.Of<IAchievementFetcher>());

        var resolved = await service.ResolveBoundSteamIdAsync(2, "76561198000000002");
        Assert.Equal("76561198000000002", resolved);
    }

    private static SteamSyncService CreateService(TestHarness harness, IAchievementFetcher fetcher) =>
        new(
            harness.Users,
            harness.Games,
            harness.UsersGames,
            harness.Achievements,
            harness.UsersAchievements,
            harness.Goals,
            harness.UnitOfWork,
            fetcher,
            Mock.Of<IGoalRefreshService>(),
            new MemoryCache(new MemoryCacheOptions()),
            MsOptions.Create(new SyncWorkerOptions()),
            NullLogger<SteamSyncService>.Instance);

    private static async Task<TestHarness> CreateHarnessAsync(User user)
    {
        var options = new DbContextOptionsBuilder<WorkerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var db = new WorkerDbContext(options);
        db.Users.Add(user);
        await db.SaveChangesAsync();

        return new TestHarness(db);
    }

    private sealed class TestHarness : IAsyncDisposable
    {
        private readonly WorkerDbContext _db;

        public TestHarness(WorkerDbContext db)
        {
            _db = db;
            Users = new UserRepository(db);
            Games = new GameRepository(db);
            UsersGames = new UsersGameRepository(db);
            Achievements = new AchievementRepository(db);
            UsersAchievements = new UsersAchievementRepository(db);
            Goals = new GoalRepository(db);
            UnitOfWork = new UnitOfWork(db);
        }

        public IUserRepository Users { get; }
        public IGameRepository Games { get; }
        public IUsersGameRepository UsersGames { get; }
        public IAchievementRepository Achievements { get; }
        public IUsersAchievementRepository UsersAchievements { get; }
        public IGoalRepository Goals { get; }
        public IUnitOfWork UnitOfWork { get; }

        public ValueTask DisposeAsync() => _db.DisposeAsync();
    }
}
