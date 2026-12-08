using Ludarium.Application;

namespace Ludarium.Api;

/// <summary>
/// Holds one computed value for a few seconds so that concurrent polls of the same summary endpoint
/// share a single database round trip instead of each recomputing it. Callers that arrive while a
/// value is being computed wait for that computation rather than starting another one.
/// </summary>
public sealed class ShortLivedCache<T>(TimeSpan lifetime, TimeProvider time) : IDisposable where T : class
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private Entry? entry;

    public async Task<T> GetAsync(Func<CancellationToken, Task<T>> compute, CancellationToken cancellationToken)
    {
        if (Fresh(Volatile.Read(ref entry)) is { } cached) return cached;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Fresh(entry) is { } current) return current;
            var value = await compute(cancellationToken);
            Volatile.Write(ref entry, new Entry(value, time.GetTimestamp()));
            return value;
        }
        finally { gate.Release(); }
    }

    private T? Fresh(Entry? candidate) =>
        candidate is not null && time.GetElapsedTime(candidate.Timestamp) < lifetime ? candidate.Value : null;

    public void Dispose() => gate.Dispose();

    private sealed record Entry(T Value, long Timestamp);
}

/// <summary>The dashboard and storage summaries behind <c>/system/status</c> and <c>/system/storage</c>.</summary>
public sealed class SystemSummaryCache(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(2);

    public ShortLivedCache<DashboardSummary> Dashboard { get; } = new(Lifetime, time);
    public ShortLivedCache<StorageSummary> Storage { get; } = new(Lifetime, time);

    public void Dispose()
    {
        Dashboard.Dispose();
        Storage.Dispose();
    }
}
