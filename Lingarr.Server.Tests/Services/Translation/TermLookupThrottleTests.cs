using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lingarr.Server.Services.Translation;
using Xunit;

namespace Lingarr.Server.Tests.Services.Translation;

public class TermLookupThrottleTests
{
    [Fact]
    public async Task RunAsync_SerializesConcurrentCalls()
    {
        var throttle = new TermLookupThrottle(TimeSpan.Zero);
        var active = 0;
        var highest = 0;

        async Task<int> Action(CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref active);
            int observed;
            while (current > (observed = Volatile.Read(ref highest)))
            {
                Interlocked.CompareExchange(ref highest, current, observed);
            }

            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref active);
            return current;
        }

        await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => throttle.RunAsync(Action, CancellationToken.None)));

        Assert.Equal(1, highest);
    }

    [Fact]
    public async Task RunAsync_WaitsMinimumIntervalBetweenCalls()
    {
        var throttle = new TermLookupThrottle(TimeSpan.FromMilliseconds(100));
        var stopwatch = Stopwatch.StartNew();

        await throttle.RunAsync(_ => Task.FromResult(1), CancellationToken.None);
        await throttle.RunAsync(_ => Task.FromResult(2), CancellationToken.None);

        Assert.True(
            stopwatch.ElapsedMilliseconds >= 90,
            $"Expected at least 90 ms between calls, measured {stopwatch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task RunAsync_QueuedCallCancelled_DoesNotRunAction()
    {
        var throttle = new TermLookupThrottle(TimeSpan.Zero);
        using var release = new CancellationTokenSource();
        using var cancelled = new CancellationTokenSource();
        var running = throttle.RunAsync(async _ =>
        {
            await Task.Delay(Timeout.Infinite, release.Token);
            return 0;
        }, CancellationToken.None);
        var actionRan = false;
        var queued = throttle.RunAsync(_ =>
        {
            actionRan = true;
            return Task.FromResult(1);
        }, cancelled.Token);
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        release.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(actionRan);
    }
}
