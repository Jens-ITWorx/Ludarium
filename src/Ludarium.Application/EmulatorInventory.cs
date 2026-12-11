namespace Ludarium.Application;

/// <summary>One emulator this release ships or can run beside itself, as pinned at build time.</summary>
public sealed record EmulatorComponent(string Key, string Name, string Version, string Source,
    IReadOnlyList<string> Platforms, bool Sidecar, string? PlayerKey = null);

public sealed record InstalledEmulator(string Key, string Name, string Version, string Source,
    IReadOnlyList<string> Platforms, bool Sidecar, bool Available);

/// <summary>
/// What this image contains. The pins live in the Dockerfiles; an architecture test keeps this list
/// equal to them, and <c>deploy/check_emulator_updates.py</c> moves both together (ADR 0091).
/// </summary>
public static class EmulatorInventory
{
    public const string EmulatorJsVersion = "4.2.3";
    public const string PlayJsCommit = "1f27232772e484bfb79364b751b84f41f4c87481";
    public const string N64WasmCommit = "bfac222f8a27287022844b47000328531834e9c1";
    public const string DolphinImage = "2609b-ls92";
    /// <summary>The Eglantine release the Switch 2 sidecar is built from (ADR 0099).</summary>
    public const string EglantineVersion = "v0.1.0-rc4";
    public const string EdenImage = "sha256:f18ec24d55266daab9a440aba5fe3e9587494cf7a9aad63f93806efe4081be83";

    private static string[] PlatformsOf(params string[] cores) => BrowserPlayPolicy.DescribePlatforms()
        .Where(platform => cores.Length == 0
            ? platform.Core is not "playjs" and not "n64wasm"
            : cores.Contains(platform.Core))
        .Select(platform => platform.Platform).ToArray();

    public static IReadOnlyList<EmulatorComponent> All { get; } =
    [
        new("emulatorjs", "EmulatorJS", EmulatorJsVersion, "https://github.com/EmulatorJS/EmulatorJS", PlatformsOf(), false),
        new("playjs", "Play!", PlayJsCommit, "https://github.com/jpd002/Play-", PlatformsOf("playjs"), false),
        new("n64wasm", "N64Wasm", N64WasmCommit, "https://github.com/nbarkhina/N64Wasm", PlatformsOf("n64wasm"), false),
        new("dolphin", "Dolphin", DolphinImage, "https://github.com/linuxserver/docker-dolphin", ["gamecube", "wii"], true, "dolphin"),
        new("eden", "Eden", EdenImage, "https://github.com/linuxserver/docker-eden", ["switch"], true, "switch"),
        new("eglantine", "Eglantine", EglantineVersion, "https://github.com/Eglantine-Community/Eglantine", ["switch2"], true, "switch2")
    ];
}
