namespace SteamSync.Worker.Infrastructure.Options;

public class SyncWorkerOptions
{
    public const string SectionName = "SyncWorker";

    /// <summary>Max concurrent Steam HTTP calls (held only around individual requests).</summary>
    public int Concurrency { get; set; } = 3;

    public int BatchSize { get; set; } = 25;

    public int SchemaTtlDays { get; set; } = 14;

    /// <summary>Skip another Steam global-percent call for an app synced within this many hours.</summary>
    public int GlobalPercentTtlHours { get; set; } = 24;

    public string NightlyCron { get; set; } = "0 0 * * *";

    public int MaxAttempts { get; set; } = 3;

    /// <summary>Max Steam Store appdetails calls during a single library sync job.</summary>
    public int MaxStoreEnrichPerLibrarySync { get; set; } = 5;

    /// <summary>
    /// When true, once at worker start enqueue <c>global_achievement_update</c> jobs for catalog
    /// games missing global percentages. Set false again after the queue drains.
    /// </summary>
    public bool EnqueueGlobalPercentBackfillOnStartup { get; set; }
}
