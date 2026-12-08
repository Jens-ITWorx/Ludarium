namespace Ludarium.Api;

public sealed record ApiRateLimitProfile(string Partition, int PermitLimit, TimeSpan Window);

public static class ApiRateLimits
{
    public static ApiRateLimitProfile For(string method, PathString path)
    {
        var expensive = path.StartsWithSegments("/api/v1/games/artwork/enrich") ||
                        path.StartsWithSegments("/api/v1/games/metadata/enrich") ||
                        path.StartsWithSegments("/api/v1/system/cheats/refresh") ||
                        path.StartsWithSegments("/api/v1/exports");
        if (expensive) return new("expensive", 12, TimeSpan.FromMinutes(1));
        return HttpMethods.IsGet(method)
            ? new("read", 1200, TimeSpan.FromMinutes(1))
            : new("mutation", 120, TimeSpan.FromMinutes(1));
    }
}
