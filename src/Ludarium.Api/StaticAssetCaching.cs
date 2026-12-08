using Microsoft.AspNetCore.StaticFiles;

namespace Ludarium.Api;

/// <summary>
/// Cache policy for the bundled web client. Vite writes every build output under <c>/assets/</c> with a
/// content hash in its name, so those files never change at a given URL and may be cached for a year.
/// <c>index.html</c> names the current hashes and must be revalidated on every load, or a browser would
/// keep running an old client after an upgrade. Every other static file (player pages, emulator cores,
/// icons) keeps the framework's default validation behaviour.
/// </summary>
public static class StaticAssetCaching
{
    public const string Immutable = "public, max-age=31536000, immutable";
    public const string Revalidate = "no-cache";

    public static bool IsHashedBuildAsset(PathString path) => path.StartsWithSegments("/assets");

    /// <summary>The file name is checked first: the SPA fallback answers an unknown path, including a
    /// stale <c>/assets/</c> URL, with <c>index.html</c>, and that answer must never become immutable.</summary>
    public static string? CacheControlFor(PathString requestPath, string fileName)
    {
        if (fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase)) return Revalidate;
        return IsHashedBuildAsset(requestPath) ? Immutable : null;
    }

    public static StaticFileOptions Options() => new()
    {
        ContentTypeProvider = StaticAssetContentTypes.Create(),
        OnPrepareResponse = context =>
        {
            if (CacheControlFor(context.Context.Request.Path, context.File.Name) is { } cacheControl)
                context.Context.Response.Headers.CacheControl = cacheControl;
        }
    };
}
