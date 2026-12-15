namespace Lingarr.Server.Interfaces.Services;

/// <summary>
/// Serializes and paces shared outbound term lookups so concurrent translation jobs
/// stay inside the provider's request rate.
/// </summary>
public interface ITermLookupThrottle
{
    Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken);

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}
