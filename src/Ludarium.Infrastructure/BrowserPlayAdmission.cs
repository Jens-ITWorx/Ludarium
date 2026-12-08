using System.Runtime.CompilerServices;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>
/// Serializes browser-play admission for stores that cannot enforce capacity themselves, while
/// delegating production PostgreSQL admission to one transaction-scoped database lock.
/// </summary>
internal static class BrowserPlayAdmission
{
    private static readonly ConditionalWeakTable<IBrowserPlayStore, SemaphoreSlim> FallbackGates = new();

    public static async Task<bool> TrySaveAsync(IBrowserPlayStore store, BrowserPlaySession session,
        int maximumConcurrentSessions, string actor, CancellationToken ct)
    {
        maximumConcurrentSessions = Math.Clamp(maximumConcurrentSessions, 1, 8);
        if (store is PostgresStore postgres)
            return await postgres.TrySaveBrowserPlaySessionAsync(session, maximumConcurrentSessions, actor, ct);

        // Test/in-memory adapters still need deterministic admission. The weak table keeps one gate
        // per store instance without extending the public store contract or retaining disposed stores.
        var gate = FallbackGates.GetValue(store, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await store.CountActiveBrowserPlaySessionsAsync(session.CreatedAt, ct) >= maximumConcurrentSessions)
                return false;
            await store.SaveBrowserPlaySessionAsync(session, actor, ct);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }
}
