using Lingarr.Server.Interfaces.Services;

namespace Lingarr.Server.Services.Translation;

/// <summary>
/// Process-wide throttle for term lookups: one request at a time, paced to a fixed
/// requests-per-minute budget. The default 300 ms spacing matches Wikimedia's
/// 200 requests per minute for unauthenticated clients with a compliant User-Agent.
/// </summary>
public class TermLookupThrottle : ITermLookupThrottle
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _minimumInterval;
    private DateTimeOffset _nextSlot = DateTimeOffset.MinValue;

    public TermLookupThrottle(TimeSpan? minimumInterval = null)
    {
        _minimumInterval = minimumInterval ?? TimeSpan.FromMilliseconds(300);
    }

    public async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var wait = _nextSlot - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken);
            }

            try
            {
                return await action(cancellationToken);
            }
            finally
            {
                _nextSlot = DateTimeOffset.UtcNow + _minimumInterval;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var until = DateTimeOffset.UtcNow + delay;
            if (until > _nextSlot)
            {
                _nextSlot = until;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
