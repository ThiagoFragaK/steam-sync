using SteamSync.Worker.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace SteamSync.Worker.Infrastructure.Steam;

/// <summary>
/// Limits concurrent Steam HTTP calls. Must only be held around individual HTTP requests
/// (e.g. in <see cref="AchievementFetcher"/>), never around whole jobs that themselves call Steam.
/// </summary>
public sealed class SteamApiThrottle : IDisposable
{
    private readonly SemaphoreSlim _gate;

    public SteamApiThrottle(IOptions<SyncWorkerOptions> options)
    {
        _gate = new SemaphoreSlim(Math.Max(1, options.Value.Concurrency));
    }

    /// <summary>Current available slots (for tests).</summary>
    public int CurrentCount => _gate.CurrentCount;

    public Task WaitAsync(CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);

    public void Release() => _gate.Release();

    public void Dispose() => _gate.Dispose();
}
