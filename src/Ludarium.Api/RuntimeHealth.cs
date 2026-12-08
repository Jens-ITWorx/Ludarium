namespace Ludarium.Api;

/// <summary>
/// Requests the web interface and the container health probe repeat on a timer. A successful answer
/// to one of them is routine and is logged at Debug; failures stay at Information so a degraded
/// probe remains visible in the default log.
/// </summary>
public static class RequestLogPolicy
{
    private static readonly PathString[] PolledPaths =
    [
        "/api/v1/system/status",
        "/api/v1/system/playability",
        "/api/v1/scans",
        "/api/v1/jobs"
    ];

    public static bool IsRoutinePoll(string method, PathString path, int statusCode) =>
        statusCode < 400 &&
        (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
        (path.StartsWithSegments("/health") || PolledPaths.Any(polled => path.StartsWithSegments(polled)));
}

/// <summary>
/// A cheap readiness check that the app-owned data directory still accepts writes. A full, read-only
/// or vanished appdata mount would otherwise let the API report ready while every write fails.
/// </summary>
public sealed class AppDataWriteProbe(string directory)
{
    public string Directory { get; } = directory;

    public bool IsWritable()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var probe = Path.Combine(Directory, $".ready-probe-{Guid.NewGuid():N}");
            using (var stream = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                stream.WriteByte(1);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
