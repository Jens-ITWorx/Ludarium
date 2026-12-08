namespace Ludarium.Api;

public sealed record ApiRateLimitProfile(string Partition, int PermitLimit, TimeSpan Window);

/// <summary>
/// Deployment protection budgets for the single-administrator API. The caller key is deliberately
/// the direct connection peer in <c>Program</c>, not a client-controlled X-Forwarded-For value.
/// Consequently a reverse proxy shares one deployment-wide budget, which is the intended posture
/// for Ludarium's single-admin model and avoids trusting spoofable forwarding headers. A future
/// multi-user model must configure exact KnownProxies/KnownIPNetworks before introducing per-client
/// forwarded-address quotas.
/// </summary>
public static class ApiRateLimits
{
    public static ApiRateLimitProfile For(string method, PathString path)
    {
        var expensive = path.StartsWithSegments("/api/v1/games/artwork/enrich") ||
                        path.StartsWithSegments("/api/v1/games/metadata/enrich") ||
                        path.StartsWithSegments("/api/v1/system/cheats/refresh") ||
                        path.StartsWithSegments("/api/v1/exports");
        // Password guesses get their own small budget; the lockout in AdminAuthService is the second limit (ADR 0093).
        // A session proves the current password to change it, so that route is a place to guess it too.
        if ((HttpMethods.IsPost(method) && path.Equals("/api/v1/auth/login")) ||
            (HttpMethods.IsPut(method) && path.Equals("/api/v1/auth/password"))) return new("login", 5, TimeSpan.FromMinutes(1));
        if (expensive) return new("expensive", 12, TimeSpan.FromMinutes(1));
        return HttpMethods.IsGet(method)
            ? new("read", 1200, TimeSpan.FromMinutes(1))
            : new("mutation", 120, TimeSpan.FromMinutes(1));
    }
}
