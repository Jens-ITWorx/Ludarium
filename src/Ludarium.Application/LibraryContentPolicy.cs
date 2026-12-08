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
        "directx", "dotnet", "vcredist", "support", "extras", "bonus", "soundtrack"
    };
    private static readonly HashSet<string> GameExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".nes", ".sfc", ".smc", ".n64", ".z64", ".v64", ".gb", ".gbc", ".gba", ".nds", ".3ds",
        ".cia", ".iso", ".cue", ".m3u", ".chd", ".cso", ".isz", ".pbp", ".xci", ".nsp", ".wbfs", ".rvz",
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

    public static string CanonicalGameTitle(string rawTitle)
    {
        var extension = Path.GetExtension(rawTitle);
        var title = (GameExtensions.Contains(extension) ? rawTitle[..^extension.Length] : rawTitle).Replace('_', ' ');
        if (title.Contains('.') && !title.Contains(". ", StringComparison.Ordinal)) title = title.Replace('.', ' ');
        title = SceneSuffix().Replace(title, string.Empty);
        title = ReleaseTag().Replace(title, string.Empty);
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
