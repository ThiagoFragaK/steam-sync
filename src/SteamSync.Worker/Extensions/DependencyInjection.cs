using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using SteamSync.Worker.Application.Achievements.Interfaces;
using SteamSync.Worker.Application.Common.Interfaces;
using SteamSync.Worker.Application.Games.Interfaces;
using SteamSync.Worker.Application.Goals;
using SteamSync.Worker.Application.Goals.Interfaces;
using SteamSync.Worker.Application.Steam;
using SteamSync.Worker.Application.Steam.Interfaces;
using SteamSync.Worker.Application.Users.Interfaces;
using SteamSync.Worker.Infrastructure.Configuration;
using SteamSync.Worker.Infrastructure.HealthChecks;
using SteamSync.Worker.Infrastructure.HealthChecks.Interfaces;
using SteamSync.Worker.Infrastructure.Messaging;
using SteamSync.Worker.Infrastructure.Messaging.Interfaces;
using SteamSync.Worker.Infrastructure.Metrics;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Infrastructure.Persistence;
using SteamSync.Worker.Infrastructure.Startup;
using SteamSync.Worker.Infrastructure.Steam;
using SteamSync.Worker.Workers;

namespace SteamSync.Worker.Extensions;

public static class DependencyInjection
{
    public static IServiceCollection AddSteamSyncWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SteamApiOptions>(configuration.GetSection(SteamApiOptions.SectionName));
        services.Configure<SyncWorkerOptions>(configuration.GetSection(SyncWorkerOptions.SectionName));
        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
        services.Configure<StartupHealthCheckOptions>(configuration.GetSection(StartupHealthCheckOptions.SectionName));

        var connectionString = configuration.GetConnectionString("Postgres")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres (or DefaultConnection) is required.");

        services.AddDbContext<WorkerDbContext>(options => options.UseNpgsql(connectionString));
        services.AddMemoryCache(options =>
        {
            options.SizeLimit = 2048;
        });
        services.AddSingleton<SteamApiThrottle>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IGameRepository, GameRepository>();
        services.AddScoped<IUsersGameRepository, UsersGameRepository>();
        services.AddScoped<IAchievementRepository, AchievementRepository>();
        services.AddScoped<IUsersAchievementRepository, UsersAchievementRepository>();
        services.AddScoped<IGoalRepository, GoalRepository>();
        services.AddScoped<ISyncRepository, SyncRepository>();
        services.AddScoped<ISyncErrorLogRepository, SyncErrorLogRepository>();
        services.AddScoped<ISteamSyncService, SteamSyncService>();
        services.AddScoped<IGoalRefreshService, GoalRefreshService>();
        services.AddScoped<UserSyncMessageHandler>();
        services.AddScoped<FirstSyncHandler>();
        services.AddScoped<GamesListSyncHandler>();
        services.AddScoped<UserAchievementsSyncHandler>();
        services.AddScoped<SyncLibraryHandler>();
        services.AddScoped<GlobalAchievementUpdateHandler>();

        services.AddHttpClient<IAchievementFetcher, AchievementFetcher>()
            .AddStandardResilienceHandler(options =>
            {
                options.Retry.MaxRetryAttempts = 3;
                options.Retry.Delay = TimeSpan.FromSeconds(1);
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(2);
                options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
            });

        services.AddSingleton<IRabbitMqConnectionFactory, RabbitMqConnectionFactory>();
        services.AddSingleton<ISyncJobPublisher, SyncJobPublisher>();

        // Startup sequence. Health checks run in registration order: Database first, then RabbitMQ.
        // No IStartupTask is registered: this worker never declares queues.
        services.AddSingleton<IStartupHealthCheck, DatabaseHealthCheck>();
        services.AddSingleton<IStartupHealthCheck, RabbitMqHealthCheck>();
        services.AddSingleton<StartupOrchestrator>();

        services.AddHostedService<SteamSyncConsumer>();
        services.AddHostedService<FirstSyncConsumer>();
        services.AddHostedService<GamesListSyncConsumer>();
        services.AddHostedService<UserAchievementsSyncHighConsumer>();
        services.AddHostedService<UserAchievementsSyncLowConsumer>();
        services.AddHostedService<SyncLibraryConsumer>();
        services.AddHostedService<GlobalAchievementUpdateConsumer>();
        services.AddHostedService<GlobalPercentBackfillWorker>();
        services.AddHostedService<DailyUpdateWorker>();

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService("steam-sync-worker"))
            .WithMetrics(m =>
            {
                m.AddMeter(SyncMetrics.MeterName)
                    .AddHttpClientInstrumentation();

                // Only export when an OTLP endpoint is configured; otherwise the default
                // exporter retries against localhost and retains idle export state.
                var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    m.AddOtlpExporter();
                }
            });

        return services;
    }
}
