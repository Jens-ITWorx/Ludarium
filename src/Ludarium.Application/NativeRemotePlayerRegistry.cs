namespace Ludarium.Application;

/// <summary>
/// The static identity of one isolated native remote player.
/// </summary>
/// <remarks>
/// Every native player is the same shape: an isolated sidecar that runs exactly one linked title
/// from a read-only mount, reached through an authenticated certificate-pinned proxy and an
/// exact-title control endpoint. Only the emulator, the platforms it owns, the container formats it
/// accepts and the controls it exposes differ. Keeping that here — instead of spread across route
/// literals, capability endpoints and UI conditionals — is what lets a new player (Azahar, xemu,
/// Cemu, Vita3K) be added by describing it rather than by copying a vertical slice.
/// </remarks>
public sealed record NativeRemotePlayer(
    string Key,
    string Emulator,
    string ProxyHost,
    string ControlHost,
    int DefaultPublicPort,
    IReadOnlyList<string> Platforms,
    IReadOnlySet<string> Extensions,
    IReadOnlySet<string> Actions,
    string SaveMode,
    int MaximumSessions,
    bool RequiresFixtureDigest)
{
    /// <summary>Route prefix of the embedded proxy, also the scope of its capability cookie.</summary>
    public string ProxyPath => $"/{Key}-player";

    public string CookieName => $"ludarium-{Key}-session";

    /// <summary>Prefix of every environment variable that configures this player.</summary>
    public string EnvironmentPrefix => $"LUDARIUM_{Key.ToUpperInvariant()}";

    /// <summary>Route segment of this player's session endpoints.</summary>
    public string SessionRoute => $"{Key}-player-sessions";

    public bool SupportsSavestates => Actions.Contains("save-state");

    public bool Owns(string? platform) => platform is not null &&
        Platforms.Contains(platform, StringComparer.OrdinalIgnoreCase);

    public bool AcceptsExtension(string? relativePath) => relativePath is not null &&
        Extensions.Contains(Path.GetExtension(relativePath));
}

public static class NativeRemotePlayerRegistry
{
    /// <summary>Nintendo Switch through the isolated Eden runtime.</summary>
    public static readonly NativeRemotePlayer Switch = new(
        Key: "switch",
        Emulator: "Eden",
        ProxyHost: "eden",
        ControlHost: "eden",
        DefaultPublicPort: 1231,
        Platforms: ["switch"],
        Extensions: Set(".xci", ".nsp"),
        Actions: Set("pause-resume", "fullscreen", "stop"),
        SaveMode: "native-persistent",
        MaximumSessions: 2,
        RequiresFixtureDigest: false);

    /// <summary>Nintendo Switch 2 through the isolated Eglantine runtime (ADR 0099).</summary>
    public static readonly NativeRemotePlayer Switch2 = new(
        Key: "switch2",
        Emulator: "Eglantine",
        ProxyHost: "eden2",
        ControlHost: "eden2",
        DefaultPublicPort: 1266,
        Platforms: ["switch2"],
        Extensions: Set(".xci", ".nsp", ".nup"),
        Actions: Set("pause-resume", "fullscreen", "stop"),
        SaveMode: "native-persistent",
        MaximumSessions: 1,
        RequiresFixtureDigest: false);

    /// <summary>GameCube and Wii through the isolated Dolphin runtime.</summary>
    public static readonly NativeRemotePlayer Dolphin = new(
        Key: "dolphin",
        Emulator: "Dolphin",
        ProxyHost: "dolphin",
        ControlHost: "dolphin",
        DefaultPublicPort: 1232,
        Platforms: ["gamecube", "wii"],
        Extensions: Set(".iso", ".gcm", ".rvz", ".gcz", ".wbfs", ".wia"),
        Actions: Set("pause-resume", "fullscreen", "save-state", "load-state", "stop"),
        SaveMode: "native-and-savestate-persistent",
        MaximumSessions: 1,
        RequiresFixtureDigest: true);

    public static IReadOnlyList<NativeRemotePlayer> All { get; } = [Switch, Switch2, Dolphin];

    /// <summary>Every platform served by a native remote player rather than by browser play.</summary>
    public static IReadOnlySet<string> Platforms { get; } =
        All.SelectMany(player => player.Platforms).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static NativeRemotePlayer? ForPlatform(string? platform) =>
        platform is null ? null : All.FirstOrDefault(player => player.Owns(platform));

    public static NativeRemotePlayer? ForKey(string? key) => key is null ? null :
        All.FirstOrDefault(player => player.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolve the single native platform a game belongs to. A game whose releases name two native
    /// platforms is deliberately unresolvable: Ludarium must never guess which disc to launch.
    /// </summary>
    public static string? ResolvePlatform(IEnumerable<string?> releasePlatforms)
    {
        var matches = releasePlatforms
            .Select(platform => platform?.Trim().ToLowerInvariant())
            .Where(platform => platform is not null && Platforms.Contains(platform))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.OrdinalIgnoreCase);
}
