using Microsoft.Extensions.Options;
using SteamSync.Worker.Infrastructure.Options;
using SteamSync.Worker.Infrastructure.Steam;

namespace SteamSync.Worker.Tests;

public class SteamApiThrottleTests
{
    [Fact]
    public async Task Throttle_is_released_after_http_slot_so_nested_job_wait_is_unnecessary()
    {
        var throttle = new SteamApiThrottle(Options.Create(new SyncWorkerOptions { Concurrency = 1 }));

        await throttle.WaitAsync(CancellationToken.None);
        Assert.Equal(0, throttle.CurrentCount);
        throttle.Release();
        Assert.Equal(1, throttle.CurrentCount);

        // Simulates AchievementFetcher pattern: acquire → HTTP → release, without holding across job work.
        await throttle.WaitAsync(CancellationToken.None);
        await Task.Yield();
        throttle.Release();
        Assert.Equal(1, throttle.CurrentCount);
    }

    [Fact]
    public async Task Concurrent_waiters_do_not_deadlock_when_slots_are_released()
    {
        var throttle = new SteamApiThrottle(Options.Create(new SyncWorkerOptions { Concurrency = 1 }));
        var entered = 0;

        async Task WorkAsync()
        {
            await throttle.WaitAsync(CancellationToken.None);
            try
            {
                Interlocked.Increment(ref entered);
                await Task.Delay(20);
            }
            finally
            {
                throttle.Release();
            }
        }

        await Task.WhenAll(WorkAsync(), WorkAsync(), WorkAsync());
        Assert.Equal(3, entered);
        Assert.Equal(1, throttle.CurrentCount);
    }
}
