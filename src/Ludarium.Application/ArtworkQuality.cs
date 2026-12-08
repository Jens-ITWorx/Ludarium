using System.Collections.ObjectModel;
using Ludarium.Domain;

namespace Ludarium.Application;

public static class ArtworkQuality
{
    public const decimal VerifiedThreshold = 80m;

    // Width / height of the platform's canonical retail front. Keep this list in canonical-id order
    // with PostgresStore.BuiltInPlatforms: the web stylesheet has a deterministic parity test that
    // compares both surfaces. Platforms without a stable physical format use an explicit 2:3
    // archival-poster profile instead of silently falling through to an unrelated case family.
    private static readonly Dictionary<string, decimal> RetailRatios =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["windows"] = 5m / 7m,
            ["dos"] = 4m / 5m,
            ["linux"] = 2m / 3m,
            ["macintosh"] = 4m / 5m,
            ["amiga"] = 4m / 5m,
            ["amiga-cd32"] = 1m / 1m,
            ["c64"] = 4m / 5m,
            ["zx-spectrum"] = 4m / 5m,
            ["atari-st"] = 4m / 5m,
            ["pc-98"] = 5m / 7m,
            ["flash"] = 2m / 3m,
            ["scummvm"] = 4m / 5m,
            ["nes"] = 5m / 7m,
            ["fds"] = 3m / 4m,
            ["snes"] = 7m / 5m,
            ["n64"] = 7m / 5m,
            ["n64dd"] = 129m / 112m,
            ["gamecube"] = 5m / 7m,
            ["wii"] = 5m / 7m,
            ["wii-u"] = 5m / 7m,
            ["switch"] = 5m / 8m,
            ["switch2"] = 5m / 8m,
            ["gb"] = 1m / 1m,
            ["gbc"] = 1m / 1m,
            ["gba"] = 1m / 1m,
            ["nds"] = 135m / 122m,
            ["3ds"] = 130m / 116m,
            ["virtual-boy"] = 1m / 1m,
            ["pokemon-mini"] = 1m / 1m,
            ["psx"] = 1m / 1m,
            ["ps2"] = 5m / 7m,
            ["ps3"] = 27m / 34m,
            ["ps4"] = 27m / 34m,
            ["ps5"] = 27m / 34m,
            ["psp"] = 3m / 5m,
            ["psvita"] = 25m / 32m,
            ["xbox"] = 5m / 7m,
            ["xbox-360"] = 5m / 7m,
            ["xbox-one"] = 27m / 34m,
            ["xbox-series"] = 27m / 34m,
            ["master-system"] = 5m / 7m,
            ["genesis"] = 5m / 7m,
            ["sega-cd"] = 5m / 7m,
            ["sega-32x"] = 5m / 7m,
            ["saturn"] = 5m / 7m,
            ["dreamcast"] = 1m / 1m,
            ["game-gear"] = 5m / 7m,
            ["sg-1000"] = 5m / 7m,
            ["atari-2600"] = 5m / 7m,
            ["atari-5200"] = 5m / 7m,
            ["atari-7800"] = 5m / 7m,
            ["atari-jaguar"] = 5m / 7m,
            ["atari-lynx"] = 13m / 16m,
            ["neo-geo"] = 4m / 5m,
            ["neo-geo-cd"] = 1m / 1m,
            ["neo-geo-pocket"] = 7m / 8m,
            ["neo-geo-pocket-color"] = 1m / 1m,
            ["pc-engine"] = 1m / 1m,
            ["pc-engine-cd"] = 1m / 1m,
            ["pc-fx"] = 1m / 1m,
            ["3do"] = 1m / 1m,
            ["colecovision"] = 5m / 7m,
            ["intellivision"] = 5m / 7m,
            ["odyssey2"] = 5m / 7m,
            ["vectrex"] = 5m / 7m,
            ["wonderswan"] = 4m / 5m,
            ["wonderswan-color"] = 2m / 3m,
            ["arcade"] = 2m / 3m,
            ["pico-8"] = 2m / 3m
        };

    // Historical scan output predates the hyphenated ids in the built-in catalog. It remains
    // readable, but aliases do not inflate the canonical profile matrix or its coverage count.
    private static readonly Dictionary<string, string> RetailRatioAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wiiu"] = "wii-u",
            ["xbox360"] = "xbox-360",
            ["xboxone"] = "xbox-one",
            ["xboxseries"] = "xbox-series",
            ["mastersystem"] = "master-system",
            ["gamegear"] = "game-gear",
            ["sega32x"] = "sega-32x",
            ["segacd"] = "sega-cd"
        };

    public static IReadOnlyDictionary<string, decimal> RetailProfileRatios { get; } =
        new ReadOnlyDictionary<string, decimal>(RetailRatios);

    public static decimal Score(int? width, int? height, decimal? ratio, string source, Confidence confidence,
        string? platform = null)
    {
        if (width is null || height is null || width <= 0 || height <= 0) return 0;
        // Steam library art is digital key art, not a photographed/scanned retail box front.
        // It remains useful provenance, but must never satisfy Ludarium's retail-cover contract.
        if (source.Equals("Steam", StringComparison.OrdinalIgnoreCase)) return 0;
        ratio ??= (decimal)width.Value / height.Value;
        var expected = ExpectedImageRatio(source, platform);
        var deviation = Math.Abs(ratio.Value - expected) / expected;
        decimal score = 0;
        if (deviation <= 0.06m) score += 50;
        else if (deviation <= 0.12m) score += 20;
        else return source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase) ? 35 : 0;
        if (width >= 500) score += 20;
        else if (width >= 300) score += 10;
        if (height >= 700) score += 20;
        else if (height >= 450) score += 10;
        score += confidence switch { Confidence.Deterministic => 15, Confidence.High => 12, Confidence.Medium => 6, _ => 0 };
        if (source.Equals("Generated", StringComparison.OrdinalIgnoreCase)) score = Math.Min(score, 25);
        if (source.Equals("Library", StringComparison.OrdinalIgnoreCase) && deviation > 0.06m) score = Math.Min(score, 45);
        return Math.Min(score, 100);
    }

    public static decimal ExpectedRatio(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return 2m / 3m;
        var id = platform.Trim();
        if (RetailRatioAliases.TryGetValue(id, out var canonical)) id = canonical;
        return RetailRatios.TryGetValue(id, out var ratio) ? ratio : 2m / 3m;
    }

    private static decimal ExpectedImageRatio(string source, string? platform) =>
        source.Equals("SteamDigital", StringComparison.OrdinalIgnoreCase) ? 2m / 3m : ExpectedRatio(platform);

    public static bool MatchesRetailProfile(GameArtwork artwork, string? platform)
    {
        var expected = ExpectedImageRatio(artwork.Source, platform ?? artwork.Platform);
        return !artwork.Source.Equals("Steam", StringComparison.OrdinalIgnoreCase) &&
            (artwork.Source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase) ||
             artwork.AspectRatio is { } ratio && Math.Abs(ratio - expected) / expected <= 0.12m);
    }

    public static GameArtwork EvaluateForPlatform(GameArtwork artwork, string? platform)
    {
        if (artwork.Source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase)) return artwork;
        var score = Score(artwork.Width, artwork.Height, artwork.AspectRatio, artwork.Source,
            artwork.Confidence, platform);
        var verified = score >= VerifiedThreshold;
        return artwork with
        {
            Platform = platform,
            QualityScore = score,
            Role = artwork.Source.Equals("SteamDigital", StringComparison.OrdinalIgnoreCase)
                ? ArtworkRole.Poster
                : verified ? ArtworkRole.VerifiedBoxFront : ArtworkRole.BoxFront,
            VerificationStatus = verified
                ? ArtworkVerificationStatus.AutomaticallyVerified
                : ArtworkVerificationStatus.NeedsReview
        };
    }

    public static GameArtwork? SelectBest(IEnumerable<GameArtwork?> candidates) => candidates
        .Where(candidate => candidate is not null && candidate.VerificationStatus != ArtworkVerificationStatus.Rejected &&
            (candidate.QualityScore > 0 || candidate.Source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase)))
        .Cast<GameArtwork>()
        .OrderByDescending(candidate => candidate.QualityScore)
        .ThenByDescending(candidate => candidate.Confidence)
        .ThenByDescending(candidate => SourcePriority(candidate.Source))
        .ThenByDescending(candidate => candidate.RetrievedAt)
        .FirstOrDefault();

    private static int SourcePriority(string source) => source.ToLowerInvariant() switch
    {
        "uploaded" => 5,
        "worldofgames" => 4,
        "launchbox" => 3,
        "libretro" => 2,
        "psxdatacenter" => 2,
        "steamdigital" => 1,
        "nintendo" => 1,
        _ => 0
    };
}
