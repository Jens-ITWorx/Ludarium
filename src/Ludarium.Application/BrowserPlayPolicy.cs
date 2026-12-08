using Ludarium.Domain;

namespace Ludarium.Application;

/// <summary>
/// One browser-playable platform.
/// </summary>
/// <param name="Extensions">Container formats a deterministic fixture has proven in the real core.</param>
/// <param name="CandidateExtensions">
/// Formats whose delivery path is implemented but not yet fixture-proven. They are recognised so the
/// interface can explain them exactly, and they fail closed until their qualification pass has run.
/// </param>
public sealed record BrowserPlayPlatform(string Platform, string Core, bool DesktopRecommended,
    IReadOnlySet<string> Extensions, bool ReleaseQualified, long MaximumBytes = 512L * 1024 * 1024,
    IReadOnlySet<string>? CandidateExtensions = null)
{
    public bool Accepts(string? extension) => extension is not null &&
        (Extensions.Contains(extension) || CandidateExtensions?.Contains(extension) == true);

    public bool IsQualified(string? extension) => extension is not null && Extensions.Contains(extension);
}

public static class BrowserPlayPolicy
{
    public const long MaximumRomBytes = 512L * 1024 * 1024;

    private static readonly Dictionary<string, BrowserPlayPlatform> Platforms =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // A platform may only become release-qualified after a deterministic ROM fixture has
            // completed the real bundled core in the browser. Keep future mappings here so they
            // remain explicit and fail closed until that evidence exists.
            ["nes"] = new("nes", "fceumm", false, Set(".nes"), true),
            ["snes"] = new("snes", "snes9x", false, Set(".sfc", ".smc"), true),
            ["gb"] = new("gb", "gambatte", false, Set(".gb"), true),
            ["gbc"] = new("gbc", "gambatte", false, Set(".gbc"), true),
            ["gba"] = new("gba", "mgba", false, Set(".gba"), true),
            ["n64"] = new("n64", "n64wasm", true, Set(".n64", ".z64", ".v64", ".zip"), true),
            ["nds"] = new("nds", "melonds", true, Set(".nds"), true),
            // A CUE sheet stands for its whole disc set; Ludarium streams the sheet and its tracks
            // together as one archive, so the size limit applies to the resolved set, not to the sheet.
            // EmulatorJS mounts that archive; a one-disc set has completed the live gate, a playlist has not.
            ["psx"] = new("psx", "pcsx_rearmed", true, Set(".chd", ".cue"), true,
                4L * 1024 * 1024 * 1024, Set(".pbp", ".m3u")),
            // A synthetic UMD image started but never reached a state the core could serialize.
            ["psp"] = new("psp", "ppsspp", true, Set(".pbp"), true,
                CandidateExtensions: Set(".iso", ".cso")),
            // Play!.js range-reads the session content as a raw block device and boots it as an ISO,
            // so it cannot mount an archive: no CUE set or playlist is offered here. Only the ISO
            // fixture has ever completed the live gate, so every compressed container and the raw
            // BIN track stay candidates until one proves the runtime decompresses them itself.
            ["ps2"] = new("ps2", "playjs", true, Set(".iso"), true,
                8L * 1024 * 1024 * 1024, Set(".cso", ".chd", ".isz", ".bin")),

            // Sega hardware the bundled genesis_plus_gx core covers. Each completed the live core gate
            // on its own pinned fixture: the core booted, ran, produced a savestate and restored it
            // into a relaunched session. That is evidence for these fixtures, not a compatibility
            // claim for every cartridge ever pressed.
            ["genesis"] = new("genesis", "genesis_plus_gx", false, Set(".md"), true,
                CandidateExtensions: Set(".gen", ".smd", ".bin")),
            ["mastersystem"] = new("mastersystem", "genesis_plus_gx", false, Set(".sms"), true),
            ["gamegear"] = new("gamegear", "genesis_plus_gx", false, Set(".gg"), true)
        };

    /// <summary>
    /// EmulatorJS cores that must stay in the image because a mapped platform uses them. The image
    /// build deletes every other core, so this list and that build step must never drift apart.
    /// Ludarium's own players (Play!.js, N64Wasm) are not EmulatorJS cores and are excluded.
    /// </summary>
    public static IReadOnlyList<string> RequiredCores { get; } =
        Platforms.Values.Select(platform => platform.Core)
            .Where(core => core is not "playjs" and not "n64wasm")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public static IReadOnlyList<BrowserPlayPlatform> DescribePlatforms() =>
        Platforms.Values.OrderBy(platform => platform.Platform, StringComparer.Ordinal).ToArray();

    public static BrowserPlayPlatform? GetPlatform(string? platform) =>
        platform is not null && Platforms.TryGetValue(platform, out var value) ? value : null;

    public static BrowserPlayCapability Evaluate(BrowserPlayCandidate? candidate, bool configured,
        bool emulatorHealthy, DateTimeOffset now)
    {
        if (candidate is null)
            return new(Guid.Empty, false, BrowserPlayState.MissingRom, "No present ROM is linked to this game.", CheckedAt: now);
        var platform = GetPlatform(candidate.Platform);
        if (!configured)
            return Unavailable(candidate, BrowserPlayState.Disabled, "Browser play is not configured.", now, platform);
        if (!candidate.SourceReadOnly)
            return Unavailable(candidate, BrowserPlayState.Disabled, "The source library is not verified read-only.", now, platform);
        if (!emulatorHealthy)
            return Unavailable(candidate, BrowserPlayState.EmulatorUnavailable, "The isolated emulator service is unavailable.", now, platform);
        if (platform is null)
            return Unavailable(candidate, BrowserPlayState.UnsupportedPlatform, "This platform is not allowlisted for browser play.", now);
        if (!platform.ReleaseQualified)
            return Unavailable(candidate, BrowserPlayState.UnsupportedPlatform,
                "This browser-emulation core is bundled but is not release-qualified by a deterministic playback fixture.", now, platform);
        if (!IsSafeRelativePath(candidate.RelativePath))
            return Unavailable(candidate, BrowserPlayState.UnsupportedFormat, "The linked ROM path is not a safe relative source path.", now, platform);
        var extension = Path.GetExtension(candidate.RelativePath);
        if (!platform.Accepts(extension) || candidate.Size <= 0 || candidate.Size > platform.MaximumBytes)
            return Unavailable(candidate, BrowserPlayState.UnsupportedFormat, "This ROM format or size is not allowlisted for browser play.", now, platform);
        if (!platform.IsQualified(extension))
            return Unavailable(candidate, BrowserPlayState.UnsupportedFormat,
                "Ludarium can deliver this container format, but it is not release-qualified by a deterministic playback fixture.",
                now, platform);
        return new(candidate.GameId, true, BrowserPlayState.Available, "Ready to play in Ludarium's isolated browser player.",
            platform.Platform, EmulatorName(platform.Core), platform.Core, platform.DesktopRecommended, now,
            BrowserGameDataPolicy.SupportsAutomaticRestore(platform.Core));
    }

    /// <summary>Every container format any platform accepts, qualified or not.</summary>
    public static IReadOnlySet<string> KnownExtensions { get; } = Platforms.Values
        .SelectMany(platform => platform.Extensions.Concat(platform.CandidateExtensions ?? new HashSet<string>()))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A CUE sheet stands for a whole disc rather than for a single playable file.</summary>
    public static bool IsCueSheet(string? relativePath) => relativePath is not null &&
        Path.GetExtension(relativePath).Equals(".cue", StringComparison.OrdinalIgnoreCase);

    /// <summary>An M3U playlist stands for a whole multi-disc game.</summary>
    public static bool IsPlaylist(string? relativePath) => relativePath is not null &&
        Path.GetExtension(relativePath).Equals(".m3u", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Choose the one artifact a browser session may stream.
    /// </summary>
    /// <remarks>
    /// Descriptors outrank what they describe, most general first: a playlist stands for the whole
    /// game, a CUE sheet for one disc, and the track files for neither. Without that order a
    /// multi-disc game looks ambiguous, because every disc and track is linked to the same game.
    /// Two playlists, two different sheets, or two unrelated playable files stay deliberately
    /// unresolvable — Ludarium must never guess which disc to load. Byte-identical copies of one disc
    /// are not a choice: they all play the same, so the first path is taken.
    /// </remarks>
    public static BrowserPlayCandidate? SelectCandidate(IReadOnlyList<BrowserPlayCandidate> candidates)
    {
        var playlists = candidates.Where(candidate => IsPlaylist(candidate.RelativePath)).ToArray();
        if (playlists.Length > 0) return playlists.Length == 1 ? playlists[0] : null;
        var sheets = candidates.Where(candidate => IsCueSheet(candidate.RelativePath)).ToArray();
        if (sheets.Length > 0)
        {
            if (sheets.Length == 1) return sheets[0];
            var identity = sheets[0].SetIdentity;
            return identity is not null && sheets.All(sheet => sheet.SetIdentity == identity)
                ? sheets.OrderBy(sheet => sheet.RelativePath, StringComparer.Ordinal).First()
                : null;
        }
        if (candidates.Count == 0) return null;
        // The same file in two folders plays the same, so it is not a choice either.
        var hash = candidates[0].Sha256;
        return candidates.Count == 1 || (hash is not null && candidates.All(candidate => candidate.Sha256 == hash))
            ? candidates.OrderBy(candidate => candidate.RelativePath, StringComparer.Ordinal).First()
            : null;
    }

    public static string SafeFileName(string relativePath) => Path.GetFileName(relativePath.Replace('\\', '/'));

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.StartsWith('\\')
            || Path.IsPathRooted(path) || path.Contains(':') || path.Contains('\0'))
            return false;
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(part => part is not "." and not "..");
    }

    private static BrowserPlayCapability Unavailable(BrowserPlayCandidate candidate, BrowserPlayState state,
        string message, DateTimeOffset now, BrowserPlayPlatform? platform = null) =>
        new(candidate.GameId, false, state, message, candidate.Platform, EmulatorName(platform?.Core), platform?.Core,
            platform?.DesktopRecommended ?? false, now);

    public static string EmulatorName(string? core) => core switch
    {
        "playjs" => "Ludarium Play!.js",
        "n64wasm" => "Ludarium N64Wasm",
        _ => "Ludarium EmulatorJS"
    };

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.OrdinalIgnoreCase);
}
