using System.Text.RegularExpressions;

namespace Ludarium.Application;

public sealed record NonGamePath(string Category, string Evidence);

public static partial class LibraryContentPolicy
{
    private static readonly HashSet<string> NonGameSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "tools", "tool", "emulators", "emulator", "retroarch", "bios", "firmware",
        ".gameyfin", ".cache", "cache", "$recycle.bin", "system volume information",
        "runtime", "_original_files", "sce_sys", "sce_module", "fakelib", "md5",
        "saves", "savegames", "screenshots", "manuals", "manual", "documentation", "docs",
        "patches", "patch", "updates", "update", "trainers", "trainer", "cheats", "keys",
        "shaders", "plugins", "logs", "covers", "cover", "artwork", "images", "imgs",
        "steam", "steamapps", "depotcache", "controller_base", "crack", "redist", "redistributables",
        "directx", "dotnet", "vcredist", "support", "extras", "bonus", "soundtrack", "cracks", "sfv", "sfvs"
    };
    private static readonly HashSet<string> GameExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".nes", ".sfc", ".smc", ".n64", ".z64", ".v64", ".gb", ".gbc", ".gba", ".nds", ".3ds",
        ".cia", ".iso", ".cue", ".m3u", ".chd", ".cso", ".isz", ".pbp", ".xci", ".nsp", ".nup", ".wbfs", ".rvz",
        ".gcm", ".gcz", ".wia", ".gdi", ".cdi", ".vpk",
        ".md", ".gen", ".smd", ".32x", ".sms", ".gg", ".sg",
        ".wad", ".wux", ".wud", ".wua", ".exe", ".msi", ".zip", ".7z"
    };

    public static NonGamePath? IdentifyNonGamePath(string relativePath)
    {
        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segment = segments.FirstOrDefault(NonGameSegments.Contains);
        if (segment is not null) return new("NonGameSupport", $"directory:{segment}");
        var fileName = segments.LastOrDefault() ?? string.Empty;
        if (SupportFileName().IsMatch(fileName)) return new("NonGameSupport", $"support-file:{fileName}");
        if (Path.GetExtension(fileName) is ".html" or ".htm")
            return new("NonGameSupport", $"web-page:{fileName}");
        var contentRoot = segments.Length > 1 && segments[0].Equals("PC", StringComparison.OrdinalIgnoreCase) ? segments[1] : null;
        return contentRoot is not null && NonGamePcRoot().IsMatch(contentRoot)
            ? new("NonGameSupport", $"pc-root:{contentRoot}")
            : null;
    }

    private static readonly HashSet<string> InstallerHelperExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".url", ".ini", ".partial", ".sfv", ".nfo", ".txt"
    };

    /// <summary>
    /// Whether a file beside a recognised Windows installer is one of the helpers repackers ship with
    /// their payloads: a verification batch file, a web shortcut, a settings file, a checksum list, a
    /// note or an interrupted download. These are only ever read by name; nothing is executed.
    /// </summary>
    public static bool IsInstallerHelperFile(string relativePath) =>
        InstallerHelperExtensions.Contains(Path.GetExtension(relativePath));

    /// <summary>
    /// Whether a file is the metadata document a title dumper writes next to a game, such as the
    /// <c>metadata.json</c> beside a Nintendo 3DS title.
    /// </summary>
    public static bool IsTitleMetadataSidecar(string relativePath) =>
        Path.GetFileName(relativePath).Equals("metadata.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A trailing run of GoodTools dump tags: region codes such as <c>(U)</c>, <c>(E)</c>, <c>(J)</c>
    /// or <c>(JUE)</c>, a version such as <c>(V1.1)</c> (<c>(V1 1)</c> once dots become spaces), and
    /// dump flags such as <c>[!]</c>, <c>[b1]</c>, <c>[a]</c>, <c>[h1C]</c>, <c>[T+Eng]</c> or <c>[C]</c>.
    /// </summary>
    /// <remarks>
    /// Shared verbatim by the .NET normaliser and the PostgreSQL title query (an ARE), so it uses only
    /// syntax both engines read the same way and is applied case-insensitively by both.
    /// </remarks>
    public const string GoodToolsTagPattern =
        @"(?:\s*(?:\((?:[UEJWFGSIKCABHDXY]|[UEJ]{2,3}|UK|NL|SW|FC|Unl|PD|M[0-9]+|V\s?[0-9]+(?:[ ._][0-9]+)*|REV\s?[0-9]+|PRG[0-9]+|Beta[0-9]*|Prototype|Hack)\)|\[(?:!p?|[abfhop][0-9]*|[abfhop][0-9]+[A-Za-z0-9+]{1,8}|T[+-][^\]]{1,24}|C|S|M|BF|x)\]))+\s*$";

    /// <summary>
    /// A trailing scene release tag: <c>&lt;REGION&gt; &lt;PLATFORM&gt;-&lt;GROUP&gt;</c> (<c>USA NDS-XPA</c>),
    /// a version followed by a platform and product id (<c>v1 120 000 PS5-PPSA15388</c>), or a region
    /// followed by a bare handheld platform (<c>USA PSV</c>). Shared with the PostgreSQL title query.
    /// </summary>
    public const string SceneReleaseTagPattern =
        @"\s+(?:(?:(?:usa|eur|europe|pal|ntsc|jpn|japan|asia|multi[0-9]*|clean)\s+)*(?:v[0-9]+(?:[ .][0-9]+)*\s+)?(?:nds|3ds|wii|wiiu|gba|psp|psv|ps2|ps3|ps4|ps5|nsw|xbox|x360)-[a-z0-9]+|(?:usa|eur|europe|pal|ntsc|jpn|japan|asia)\s+(?:nds|3ds|wii|wiiu|gba|psp|psv|ps2|ps3|ps4|ps5|nsw))$";

    /// <summary>
    /// Trademark, registered and copyright signs. They are folded out of the key titles are matched and
    /// grouped by, so <c>Game™</c> and <c>Game</c> are one game; the displayed title keeps them.
    /// </summary>
    public const string TrademarkSigns = "\u2122\u00AE\u00A9";

    /// <summary>
    /// The key titles are matched and grouped by: case, surrounding and repeated whitespace and
    /// trademark signs are folded. The title itself, and the original name it came from, are kept.
    /// </summary>
    public static string TitleMatchKey(string title)
    {
        var folded = new string(title.Where(character => !TrademarkSigns.Contains(character)).ToArray());
        return Whitespace().Replace(folded, " ").Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The one media type a group of artifacts settles on once an operator accepts
    /// <paramref name="platform"/> for them, or null when their evidence disagrees or settles nothing.
    /// </summary>
    /// <remarks>
    /// A known artifact keeps its type. An unknown one is classified again from its extension with the
    /// accepted platform as the directory evidence, which resolves an extension/folder conflict and
    /// makes a raw .bin or .img a disc track on a disc platform. No file is read.
    /// </remarks>
    public static Domain.MediaType? InferAcceptedMediaType(IEnumerable<Domain.Artifact> artifacts, string platform)
    {
        var types = artifacts.Select(artifact => artifact.MediaType != Domain.MediaType.Unknown ? artifact.MediaType
            : ArtifactAnalysis.Classify(artifact.RelativePath, ReadOnlySpan<byte>.Empty, platform).MediaType).Distinct().ToArray();
        return types is [var single] && single != Domain.MediaType.Unknown ? single : null;
    }

    /// <summary>
    /// Validate an operator's folder exclusion: a relative pattern ending in <c>/*</c> whose folder part
    /// has no wildcard. Returns the folder prefix, ending in a slash.
    /// </summary>
    public static string ExclusionPrefix(string? pathPattern)
    {
        var pattern = pathPattern?.Trim().Replace('\\', '/');
        if (pattern is null || !pattern.EndsWith("/*", StringComparison.Ordinal) || pattern.StartsWith('/') ||
            pattern.Contains("..", StringComparison.Ordinal) || pattern[..^1].IndexOfAny(['*', '?']) >= 0 || pattern.Length < 3)
            throw new ArgumentException("A bounded relative folder pattern ending in /* is required.", nameof(pathPattern));
        return pattern[..^1];
    }

    public static string CanonicalGameTitle(string rawTitle)
    {
        var extension = Path.GetExtension(rawTitle);
        var title = (GameExtensions.Contains(extension) ? rawTitle[..^extension.Length] : rawTitle).Replace('_', ' ');
        if (title.Contains('.') && !title.Contains(". ", StringComparison.Ordinal)) title = title.Replace('.', ' ');
        title = SceneSuffix().Replace(title, string.Empty);
        title = SceneReleaseTag().Replace(title, string.Empty);
        title = ReleaseTag().Replace(title, string.Empty);
        title = GoodToolsTags().Replace(title, string.Empty);
        title = BracketMetadata().Replace(title, string.Empty);
        title = ParenthesizedMetadata().Replace(title, string.Empty);
        title = DiscSuffix().Replace(title, string.Empty);
        title = PlatformSuffix().Replace(title, string.Empty);
        title = ProductCodeSuffix().Replace(title, string.Empty);
        title = DanglingMetadata().Replace(title, string.Empty);
        title = ParenthesizedMetadata().Replace(title, string.Empty);
        title = DuplicatePossessive().Replace(title, "$1's");
        title = CatalogSequence().Replace(title, string.Empty);
        title = Whitespace().Replace(title, " ").Trim(' ', '-', '.');
        return string.IsNullOrWhiteSpace(title) ? rawTitle.Trim() : title;
    }

    [GeneratedRegex(@"(?i)\s*(?:[-–]\s*)?(?:duplex|codex|flt|reloaded|skidrow|gog|razor1911|venom|psypsp|internal-ps5b)\s*$")]
    private static partial Regex SceneSuffix();

    [GeneratedRegex(@"(?i)\s*\[(?:fitgirl(?: monkey)? repack|dodi repack|gog|portable|repack|update[^\]]*|[a-z0-9]{6})\]\s*$")]
    private static partial Regex BracketMetadata();

    [GeneratedRegex(GoodToolsTagPattern, RegexOptions.IgnoreCase)]
    private static partial Regex GoodToolsTags();

    [GeneratedRegex(SceneReleaseTagPattern, RegexOptions.IgnoreCase)]
    private static partial Regex SceneReleaseTag();

    [GeneratedRegex(@"(?i)\s+(?:(?:usa|eur|pal|ntsc)\s+)?(?:multi\d+\s+)?(?:clean\s+)?(?:nds|3ds|wii|gba|psp|ps2|ps3|ps4|ps5|nsw)-[a-z0-9]+$")]
    private static partial Regex ReleaseTag();

    [GeneratedRegex(@"(?i)\s*\((?:usa|europe|japan|world|australia|korea|asia)(?:[^)]*)\)\s*(?:\([^)]*\)\s*)*$")]
    private static partial Regex ParenthesizedMetadata();

    [GeneratedRegex(@"(?i)\s*(?:\(|\[)?(?:disc|disk|cd)\s*\d+(?:\)|\])?\s*$")]
    private static partial Regex DiscSuffix();

    [GeneratedRegex(@"(?i)(?:\s+|-\s*)(?:ps[1-5]|playstation\s*[1-5]?|psp|ps\s*vita|xbox(?:\s*(?:one|360|series\s*[xs]))?|switch|wiiu?|gamecube|n64|snes|nes|gba|gbc|game\s*boy(?:\s*(?:advance|color))?|nds|3ds)\s*$")]
    private static partial Regex PlatformSuffix();

    [GeneratedRegex(@"(?i)\s*(?:\[(?:u|e|j|ntsc(?:-[uj])?|pal|scus-\d+|sles-\d+|slus-\d+|ul[eus]-\d+)\]\s*)+$")]
    private static partial Regex ProductCodeSuffix();

    [GeneratedRegex(@"(?i)\s*[\[(](?:usa|eur(?:ope)?|japan|world|australia|korea|asia|v(?:er(?:sion)?)?\s*\d+)[^\])]*$")]
    private static partial Regex DanglingMetadata();

    [GeneratedRegex(@"(?i)\b([a-z]+)s's\b")]
    private static partial Regex DuplicatePossessive();

    [GeneratedRegex(@"^\d{3,5}\s*-\s*")]
    private static partial Regex CatalogSequence();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(?i)^(?:steam|fmt-v\d.*|frosty\s*mod\s*tool.*|.*(?:dlc\s*unlocker|emulator|trainer|crack|keygen|mod\s*manager|save\s*editor).*)$")]
    private static partial Regex NonGamePcRoot();

    [GeneratedRegex(@"(?i)^(?:readme|changelog|changes|license|licence|credits|manual|compatibility)(?:[._ -].*)?\.(?:txt|md|pdf|nfo|html?)$|^(?:prod|title|console)\.keys$")]
    private static partial Regex SupportFileName();
}
