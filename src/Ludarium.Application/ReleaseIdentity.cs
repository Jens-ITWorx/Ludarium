using System.Reflection;

namespace Ludarium.Application;

/// <summary>
/// Runtime release identity derived from the repository VERSION file through MSBuild.
/// </summary>
public static class ReleaseIdentity
{
    private static readonly string ResolvedVersion = ResolveVersion();

    public static string Version => ResolvedVersion;
    public static string UserAgent => $"Ludarium/{ResolvedVersion}";

    private static string ResolveVersion()
    {
        var informational = typeof(ReleaseIdentity).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
            throw new InvalidOperationException("The Ludarium informational version is missing.");
        return informational.Split('+', 2, StringSplitOptions.TrimEntries)[0];
    }
}
