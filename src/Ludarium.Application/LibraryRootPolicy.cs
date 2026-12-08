namespace Ludarium.Application;

/// <summary>
/// Where an operator may point a library. The production images set <see cref="EnvironmentVariable"/>
/// to <c>/library</c>, the directory the read-only source mounts live under, so the API can never be
/// asked to scan its own data, the database or the container filesystem. Without the variable (a
/// developer machine) every absolute path is accepted.
/// </summary>
public static class LibraryRootPolicy
{
    public const string EnvironmentVariable = "LUDARIUM_LIBRARY_ROOT";

    /// <summary>Why <paramref name="path"/> may not become a library, or null when it may.</summary>
    public static string? Refusal(string? path, string? requiredRoot)
    {
        if (string.IsNullOrWhiteSpace(requiredRoot)) return null;
        if (string.IsNullOrWhiteSpace(path)) return "A library path is required.";
        var root = Normalize(requiredRoot);
        var candidate = Normalize(path);
        // Normalisation resolves "..", so "/library/../app/data" is judged as "/app/data".
        return candidate.StartsWith(root + "/", StringComparison.Ordinal) && candidate.Length > root.Length + 1
            ? null
            : $"Library paths must be a folder under {root}/, where the read-only sources are mounted.";
    }

    private static string Normalize(string path)
    {
        var segments = new Stack<string>();
        foreach (var segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..") { if (segments.Count > 0) segments.Pop(); continue; }
            segments.Push(segment);
        }
        return "/" + string.Join('/', segments.Reverse());
    }
}
