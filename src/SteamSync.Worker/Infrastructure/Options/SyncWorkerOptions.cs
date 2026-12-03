namespace SteamSync.Worker.Infrastructure.Options;

public class SyncWorkerOptions
{
    public const string SectionName = "SyncWorker";

    /// <summary>Max concurrent Steam HTTP calls (held only around individual requests).</summary>
    public int Concurrency { get; set; } = 3;

    public int BatchSize { get; set; } = 25;

    public int SchemaTtlDays { get; set; } = 14;

    /// <summary>Skip another Steam global-percent call for an app synced within this many days.</summary>
    public int GlobalPercentTtlDays { get; set; } = 30;

    public string NightlyCron { get; set; } = "0 0 * * *";

    public int MaxAttempts { get; set; } = 3;

    /// <summary>Max Steam Store appdetails calls during a single library sync job.</summary>
    public int MaxStoreEnrichPerLibrarySync { get; set; } = 5;
}
