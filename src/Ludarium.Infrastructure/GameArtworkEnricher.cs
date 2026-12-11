using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed record ArtworkEnrichmentResult(int Games, int AlreadyAvailable, int Downloaded, int Unmatched, int Failed);
internal sealed record RetailArtworkSource(string Url, string Provider, string MatchMethod, string ExternalId);

public sealed partial class GameArtworkEnricher(GameArtworkStore artworkStore, ILudariumStore store)
{
    // Public addresses only, no automatic redirects: every URL and redirect hop is checked against
    // ArtworkHosts by OutboundHttp.SendAsync before it is fetched.
    private static readonly HttpClient Client = OutboundHttp.CreateClient(TimeSpan.FromSeconds(20), decompress: true);

    /// <summary>
    /// The hosts artwork, artwork indexes and catalogs are fetched from. A provider response (the
    /// Nintendo search's <c>image_url</c>, an index entry) can only select a file on one of these.
    /// A leading dot also admits subdomains.
    /// </summary>
    internal static readonly IReadOnlyList<string> ArtworkHosts =
    [
        "thumbnails.libretro.com",
        "gamesdb-images.launchbox.gg",
        "gamesdb.launchbox-app.com",
        ".nintendo-europe.com",
        "www.wog.ch",
        "psxdatacenter.com",
        "shared.cloudflare.steamstatic.com"
    ];

    internal static bool IsAllowedArtworkSource(Uri uri) => OutboundHttp.IsHttpsHost(uri, ArtworkHosts);

    /// <summary>An absolute https URL on an allowed artwork host, or null. Scheme-relative URLs are read as https.</summary>
    internal static Uri? AllowedArtworkUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsAllowedArtworkSource(uri) ? uri : null;
    }
    private static readonly SemaphoreSlim NetworkSlots = new(4, 4);
    private static readonly SemaphoreSlim EnrichmentGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task<IReadOnlyDictionary<string, string>>> indexes = new(StringComparer.OrdinalIgnoreCase);
    private Task<IReadOnlyDictionary<string, string>>? launchBoxIndex;

    private static readonly Dictionary<string, string> LibretroPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nes"] = "Nintendo - Nintendo Entertainment System",
        ["snes"] = "Nintendo - Super Nintendo Entertainment System",
        ["n64"] = "Nintendo - Nintendo 64",
        ["gb"] = "Nintendo - Game Boy",
        ["gbc"] = "Nintendo - Game Boy Color",
        ["gba"] = "Nintendo - Game Boy Advance",
        ["nds"] = "Nintendo - Nintendo DS",
        ["3ds"] = "Nintendo - Nintendo 3DS",
        ["gamecube"] = "Nintendo - GameCube",
        ["wii"] = "Nintendo - Wii",
        ["wiiu"] = "Nintendo - Wii U",
        ["wii-u"] = "Nintendo - Wii U",
        ["psx"] = "Sony - PlayStation",
        ["ps2"] = "Sony - PlayStation 2",
        ["psp"] = "Sony - PlayStation Portable",
        ["psvita"] = "Sony - PlayStation Vita",
        ["ps4"] = "Sony - PlayStation 4",
        ["xbox"] = "Microsoft - Xbox",
        ["xbox360"] = "Microsoft - Xbox 360",
        ["xbox-360"] = "Microsoft - Xbox 360"
    };
    private static readonly Dictionary<string, string> LaunchBoxPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["windows"] = "Windows",
        ["ps5"] = "Sony Playstation 5",
        ["ps4"] = "Sony Playstation 4",
        ["psvita"] = "Sony Playstation Vita",
        ["psp"] = "Sony PSP",
        ["ps2"] = "Sony Playstation 2",
        ["psx"] = "Sony Playstation",
        ["switch"] = "Nintendo Switch",
        ["switch2"] = "Nintendo Switch 2",
        ["wiiu"] = "Nintendo Wii U",
        ["wii-u"] = "Nintendo Wii U",
        ["wii"] = "Nintendo Wii",
        ["gamecube"] = "Nintendo GameCube",
        ["3ds"] = "Nintendo 3DS",
        ["nds"] = "Nintendo DS",
        ["n64"] = "Nintendo 64",
        ["gba"] = "Nintendo Game Boy Advance",
        ["gbc"] = "Nintendo Game Boy Color",
        ["gb"] = "Nintendo Game Boy",
        ["snes"] = "Super Nintendo Entertainment System",
        ["nes"] = "Nintendo Entertainment System",
        ["xbox"] = "Microsoft Xbox",
        ["xbox360"] = "Microsoft Xbox 360",
        ["xbox-360"] = "Microsoft Xbox 360"
    };
    private static readonly Dictionary<string, string> ArtworkLookupAliases = new(StringComparer.Ordinal)
    {
        ["callofdutymw2cr"] = "Call of Duty Modern Warfare 2 Campaign Remastered",
        ["callofdutyblackops6ps5internalps5b"] = "Call of Duty Black Ops 6",
        ["dishonoredcollection"] = "Dishonored",
        ["disneysabugslife"] = "A Bug's Life",
        ["destroyallhumans2"] = "Destroy All Humans 2 Reprobed",
        ["fable3"] = "Fable III",
        ["legolotr"] = "LEGO The Lord of the Rings",
        ["legopirates"] = "LEGO Pirates of the Caribbean The Video Game",
        ["lifeisstrangereunionps5unlimited"] = "Life is Strange Reunion",
        ["marioluigibowsersinsidestorybowsersjr"] = "Mario & Luigi Bowser's Inside Story",
        ["pokemonheartgold"] = "Pokemon HeartGold Version",
        ["pokemonred"] = "Pokemon Red Version",
        ["pokemonsoulsilver"] = "Pokemon SoulSilver Version",
        ["pokemonyellowversion"] = "Pokemon Yellow Version Special Pikachu Edition",
        ["spidermanmilesmorales"] = "Marvel's Spider-Man Miles Morales",
        ["spidermanremastered"] = "Marvel's Spider-Man Remastered",
        ["skyrim"] = "The Elder Scrolls V Skyrim Special Edition",
        ["supermariobroswonders"] = "Super Mario Bros. Wonder",
        ["thejakanddaxtertrilogy"] = "The Jak and Daxter Collection",
        ["thewalkingdeadseries"] = "The Walking Dead The Telltale Definitive Series",
        ["tetrispsn"] = "Tetris",
        ["tropico6tropicanshores"] = "Tropico 6",
        ["watchdogs2"] = "Watch Dogs 2"
    };
    private static readonly Dictionary<string, (string Image, string Product, string Provider, string MatchMethod)> CuratedArtwork = new(StringComparer.Ordinal)
    {
        ["ps4\0callofdutymodernwarfareremastered"] = ("https://www.wog.ch/nas/cover_xl/p4/ps4_codmodernwarfareremasterede.jpg", "https://www.wog.ch/en/index.cfm/details/product/106672-Call-of-Duty-Modern-Warfare-Remastered", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps4\0reddeadredemption2"] = ("https://www.wog.ch/nas/cover_xl/p4/ps4_reddeadredemption2e.jpg", "https://www.wog.ch/en/index.cfm/details/product/54382-Red-Dead-Redemption-2-EN", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps4\0theelderscrollsvskyrimspecial"] = ("https://www.wog.ch/nas/cover_xl/p4/ps4_elderscrollsvskyrimse.jpg", "https://www.wog.ch/en/index.cfm/details/product/52191-The-Elder-Scrolls-5-Skyrim-Special-Edition", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps4\0uncharted4athiefsend"] = ("https://www.wog.ch/nas/cover_xl/p4/ps4_uncharted4hits.jpg", "https://www.wog.ch/en/index.cfm/details/product/36565-Uncharted-4-A-Thiefs-End", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["switch2\0supermariobroswonder"] = ("https://www.wog.ch/nas/cover_xl/s2/s2_supermariobroswonderplusbellabelparke.jpg", "https://www.wog.ch/en/index.cfm/details/product/245032-Super-Mario-Bros-Wonder-Nintendo-Switch-2-Edition-Bellabel-Park", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["switch2\0yoshiandthemysteriousbook"] = ("https://www.wog.ch/nas/cover_xl/s2/s2_yoshiandthemysteriousbook.jpg", "https://www.wog.ch/en/index.cfm/details/product/244143-Yoshi-and-the-Mysterious-Book-EN", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0asterixandobelixslapthemall"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_asterixobelixslapthemalle.jpg", "https://www.wog.ch/en/index.cfm/details/product/163417-Asterix-Obelix-Slap-them-All", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0callofdutyblackops6"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_callofdutyblackops6e.jpg", "https://www.wog.ch/en/index.cfm/details/product/205943-Call-of-Duty-Black-Ops-6-EN", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0destroyallhumans2reprobed"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_destroyallhumans2reprobede.jpg", "https://www.wog.ch/en/index.cfm/details/product/213841-Destroy-All-Humans-2-Reprobed", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0evilgenius2worlddomination"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_evilgenius2worlddominatione.jpg", "https://www.wog.ch/en/index.cfm/details/product/179758-Evil-Genius-2-World-Domination", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0lifeisstrangereunion"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_lifeisstrangereunion.jpg", "https://www.wog.ch/en/index.cfm/details/product/240467-Life-is-Strange-Reunion", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0pragmata"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_pragmatad.jpg", "https://www.wog.ch/en/index.cfm/details/product/248802-PRAGMATA", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0rollercoastertycoonadventures"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_rollercoastertycoonadventuresdeluxee.jpg", "https://www.wog.ch/en/index.cfm/details/product/184680-RollerCoaster-Tycoon-Adventures-Deluxe", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["ps5\0twopointmuseum"] = ("https://www.wog.ch/nas/cover_xl/p5/p5_twopointmuseumexploreredition.jpg", "https://www.wog.ch/en/index.cfm/details/product/210671-Two-Point-Museum-Explorer-Edition", "WorldOfGames", "curated-retailer-platform-box-front"),
        ["psx\0abugslife"] = ("https://psxdatacenter.com/images/hires/U/D/SCUS-94288/SCUS-94288-F-ALL.jpg", "https://psxdatacenter.com/games/U/D/SCUS-94288.html", "PSXDataCenter", "curated-serial-platform-box-front"),
        ["windows\0moviestycoon"] = ("https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/2659050/library_600x900_2x.jpg", "https://store.steampowered.com/app/2659050/Movies_Tycoon/", "SteamDigital", "verified-digital-only-storefront-front")
    };

    public async Task<ArtworkEnrichmentResult> EnrichAsync(
        IReadOnlyList<Game> games,
        IReadOnlyList<Release> releases,
        CancellationToken cancellationToken,
        Func<int, int, Task>? progress = null)
    {
        await EnrichmentGate.WaitAsync(cancellationToken);
        try
        {
            var byGame = releases.GroupBy(release => release.GameId).ToDictionary(group => group.Key, group => group.ToArray());
            var already = 0;
            var downloaded = 0;
            var unmatched = 0;
            var failed = 0;
            foreach (var game in games)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var platforms = byGame.GetValueOrDefault(game.Id)?
                    .Select(item => item.Platform)
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray() ?? [];
                var anySelected = false;
                var anyDownloaded = false;
                var anyFailure = false;
                foreach (var platform in platforms)
                {
                    GameArtwork? selected = await store.GetSelectedGameArtworkAsync(game.Id, cancellationToken, platform);
                    // An operator's choice or upload is a manual override (safety invariant 11): it is neither
                    // re-scored, which would overwrite its verification, nor replaced by a provider match.
                    if (IsOperatorDecision(selected))
                    {
                        anySelected = true;
                        continue;
                    }
                    if (selected is not null)
                    {
                        var evaluated = ArtworkQuality.EvaluateForPlatform(selected, platform);
                        if (evaluated != selected) await store.UpsertGameArtworkAsync(evaluated, cancellationToken);
                        selected = evaluated;
                        if (await artworkStore.OpenAsync(game.Id, cancellationToken, selected.Id, fallbackToCurrent: false) is { } existing)
                            await existing.Content.DisposeAsync();
                        else selected = null;
                        if (selected?.QualityScore >= ArtworkQuality.VerifiedThreshold)
                        {
                            anySelected = true;
                            continue;
                        }
                        if (selected is not null && selected.QualityScore == 0)
                        {
                            await store.UpsertGameArtworkAsync(selected with { Selected = false }, cancellationToken);
                            selected = null;
                        }
                    }

                    try
                    {
                        var excludedProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var candidates = new List<GameArtwork>();
                        var candidateFailure = false;
                        while (excludedProviders.Count < 4)
                        {
                            var source = await FindAsync(game.Title, platform, cancellationToken, excludedProviders);
                            if (source is null) break;
                            excludedProviders.Add(source.Provider);
                            try
                            {
                                await using var content = await DownloadAsync(source.Url, cancellationToken);
                                await artworkStore.SaveAsync(game.Id, content, content.Length, cancellationToken, source.Provider);
                                if (await artworkStore.DescribeAsync(game.Id, source.Provider,
                                    source.MatchMethod, Confidence.High, cancellationToken, platform, source.ExternalId) is { } artwork)
                                {
                                    var candidate = ArtworkQuality.EvaluateForPlatform(artwork with { Selected = false }, platform);
                                    await store.UpsertGameArtworkAsync(candidate, cancellationToken);
                                    candidates.Add(candidate);
                                    if (candidate.QualityScore >= ArtworkQuality.VerifiedThreshold) break;
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                            catch { candidateFailure = true; }
                        }
                        var best = ArtworkQuality.SelectBest(candidates.Append(selected));
                        if (best is not null)
                        {
                            await store.SelectGameArtworkAsync(game.Id, best.Id, cancellationToken);
                            anySelected = true;
                            anyDownloaded |= candidates.Count > 0;
                        }
                        else if (candidateFailure) anyFailure = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch { anyFailure = true; }
                }
                if (anyDownloaded) downloaded++;
                else if (anySelected) already++;
                else if (anyFailure) failed++;
                else unmatched++;
                if (progress is not null) await progress(already + downloaded + unmatched + failed, games.Count);
            }
            return new(games.Count, already, downloaded, unmatched, failed);
        }
        finally { EnrichmentGate.Release(); }
    }

    internal static bool IsOperatorDecision(GameArtwork? selected) =>
        selected is not null &&
        (selected.VerificationStatus == ArtworkVerificationStatus.ManuallyVerified ||
         selected.Source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase));

    private async Task<RetailArtworkSource?> FindAsync(string title, string? platform, CancellationToken cancellationToken,
        HashSet<string>? excludedProviders = null)
    {
        excludedProviders ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        title = ArtworkLookupTitle(title);
        var curatedSource = FindCuratedRetailArtwork(title, platform);
        if (curatedSource is not null && !excludedProviders.Contains(curatedSource.Provider)) return curatedSource;
        if (!excludedProviders.Contains("Libretro") && platform is not null && LibretroPlatforms.TryGetValue(platform, out var playlist))
        {
            var index = await indexes.GetOrAdd(playlist, key => LoadLibretroIndexAsync(key, cancellationToken));
            var normalizedTitle = Normalize(title);
            if (!index.TryGetValue(normalizedTitle, out var file))
            {
                file = index
                    .Where(candidate => IsLikelyMatch(normalizedTitle, candidate.Key))
                    .OrderByDescending(candidate => Similarity(normalizedTitle, candidate.Key))
                    .Select(candidate => candidate.Value)
                    .FirstOrDefault();
            }
            if (file is not null)
            {
                var root = $"https://thumbnails.libretro.com/{Uri.EscapeDataString(playlist).Replace("%20", "%20")}/Named_Boxarts/";
                var url = root + Uri.EscapeDataString(file).Replace("%2F", "/");
                return new(url, "Libretro", "provider-title-platform-box-front", url);
            }
        }
        if (!excludedProviders.Contains("Nintendo") && platform is ("switch" or "switch2" or "3ds" or "wii"))
        {
            var nintendo = await FindNintendoAsync(title, platform, cancellationToken);
            if (nintendo is not null) return new(nintendo.Value.Url, nintendo.Value.Provider,
                "provider-title-platform-box-front", nintendo.Value.Url);
        }
        if (!excludedProviders.Contains("LaunchBox") && platform is not null && LaunchBoxPlatforms.TryGetValue(platform, out var launchBoxPlatform))
        {
            launchBoxIndex ??= LoadLaunchBoxIndexAsync(cancellationToken);
            var launchBox = await launchBoxIndex;
            var launchBoxPrefix = launchBoxPlatform + "\0";
            var launchBoxTitle = Normalize(title);
            if (!launchBox.TryGetValue(launchBoxPrefix + launchBoxTitle, out var image))
            {
                image = launchBox
                    .Where(candidate => candidate.Key.StartsWith(launchBoxPrefix, StringComparison.Ordinal) &&
                        IsLikelyMatch(launchBoxTitle, candidate.Key[launchBoxPrefix.Length..]))
                    .OrderByDescending(candidate => Similarity(launchBoxTitle, candidate.Key[launchBoxPrefix.Length..]))
                    .Select(candidate => candidate.Value)
                    .FirstOrDefault();
            }
            if (image is not null)
            {
                var url = $"https://gamesdb-images.launchbox.gg/{Uri.EscapeDataString(image)}";
                return new(url, "LaunchBox", "provider-title-platform-box-front", url);
            }
        }
        return null;
    }

    internal static RetailArtworkSource? FindCuratedRetailArtwork(string title, string? platform)
    {
        if (platform is null) return null;
        var lookupTitle = ArtworkLookupTitle(title);
        return CuratedArtwork.TryGetValue(platform.ToLowerInvariant() + "\0" + Normalize(lookupTitle), out var curated)
            ? new(curated.Image, curated.Provider, curated.MatchMethod, curated.Product)
            : null;
    }

    private async Task<IReadOnlyDictionary<string, string>> LoadLaunchBoxIndexAsync(CancellationToken cancellationToken)
    {
        var catalogDirectory = Path.Combine(Path.GetDirectoryName(artworkStore.DirectoryPath)!, "catalogs");
        Directory.CreateDirectory(catalogDirectory);
        var catalogPath = Path.Combine(catalogDirectory, "launchbox-metadata.zip");
        if (!File.Exists(catalogPath) || new FileInfo(catalogPath).Length is < 1_000_000 or > 128 * 1024 * 1024)
            await DownloadCatalogAsync("https://gamesdb.launchbox-app.com/Metadata.zip", catalogPath, 128 * 1024 * 1024, cancellationToken);

        using var archive = ZipFile.OpenRead(catalogPath);
        var entry = archive.GetEntry("Metadata.xml") ?? throw new InvalidDataException("LaunchBox metadata entry is missing.");
        if (entry.Length > 650L * 1024 * 1024 || entry.CompressedLength == 0 || entry.Length / entry.CompressedLength > 20)
            throw new InvalidDataException("LaunchBox metadata exceeds its extraction safety limits.");
        await using var input = entry.Open();
        using var reader = XmlReader.Create(input, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var platformNames = LaunchBoxPlatforms.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var games = new Dictionary<int, string>();
        var images = new Dictionary<string, (int Priority, string File)>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Name is not ("Game" or "GameImage")) continue;
            var elementName = reader.Name;
            using var subtree = reader.ReadSubtree();
            string? name = null, platform = null, type = null, file = null;
            int id = 0;
            while (subtree.Read())
            {
                if (subtree.NodeType != XmlNodeType.Element) continue;
                switch (subtree.Name)
                {
                    case "Name": name = subtree.ReadElementContentAsString(); break;
                    case "Platform": platform = subtree.ReadElementContentAsString(); break;
                    case "DatabaseID":
                        if (!int.TryParse(subtree.ReadElementContentAsString(), out id)) id = 0;
                        break;
                    case "Type": type = subtree.ReadElementContentAsString(); break;
                    case "FileName": file = subtree.ReadElementContentAsString(); break;
                }
            }
            if (elementName == "Game" && id > 0 && name is not null && platform is not null && platformNames.Contains(platform))
                games[id] = platform + "\0" + Normalize(name);
            else if (elementName == "GameImage" && id > 0 && file is not null && type is not null && games.TryGetValue(id, out var key))
            {
                var priority = type switch { "Box - Front" => 0, "Box - Front - Reconstructed" => 1, "Box - 3D" => 2, _ => 99 };
                if (priority < 99 && (!images.TryGetValue(key, out var current) || priority < current.Priority)) images[key] = (priority, file);
            }
        }
        return images.ToDictionary(pair => pair.Key, pair => pair.Value.File, StringComparer.Ordinal);
    }

    private static async Task DownloadCatalogAsync(string url, string destination, long maximumBytes, CancellationToken cancellationToken)
    {
        var temporary = destination + ".tmp";
        await NetworkSlots.WaitAsync(cancellationToken);
        try
        {
            using var response = await OutboundHttp.SendAsync(Client, new Uri(url), IsAllowedArtworkSource, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length > maximumBytes) throw new InvalidDataException("Artwork catalog exceeds its download limit.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (output.Length + read > maximumBytes) throw new InvalidDataException("Artwork catalog exceeds its download limit.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await output.FlushAsync(cancellationToken);
            File.Move(temporary, destination, true);
        }
        finally { NetworkSlots.Release(); if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task<(string Url, string Provider)?> FindNintendoAsync(string title, string platform, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString(SearchTitle(title));
        var url = $"https://search.nintendo-europe.com/en/select?q={query}&fq=type%3AGAME&rows=12&wt=json";
        await NetworkSlots.WaitAsync(cancellationToken);
        try
        {
            using var response = await OutboundHttp.SendAsync(Client, new Uri(url), IsAllowedArtworkSource, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var json = await ReadTextBoundedAsync(response.Content, 2 * 1024 * 1024, cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("response", out var result) ||
                !result.TryGetProperty("docs", out var items)) return null;
            var wanted = Normalize(title);
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("title", out var name) || !IsLikelyMatch(wanted, Normalize(name.GetString() ?? ""))) continue;
                if (!MatchesNintendoPlatform(item, platform)) continue;
                // The image URL comes from the provider's response; only a Nintendo host is fetched.
                if (item.TryGetProperty("image_url", out var image) && image.ValueKind == JsonValueKind.String &&
                    AllowedArtworkUri(image.GetString()) is { } cover)
                    return (cover.AbsoluteUri, "Nintendo");
            }
            return null;
        }
        finally { NetworkSlots.Release(); }
    }

    private static bool MatchesNintendoPlatform(JsonElement item, string platform)
    {
        if (!item.TryGetProperty("system_names_txt", out var systems) || systems.ValueKind != JsonValueKind.Array) return platform == "switch";
        var expected = platform switch { "switch" => "Nintendo Switch", "switch2" => "Nintendo Switch 2", "3ds" => "Nintendo 3DS", "wii" => "Wii", _ => "" };
        return systems.EnumerateArray().Any(value => string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<IReadOnlyDictionary<string, string>> LoadLibretroIndexAsync(string playlist, CancellationToken cancellationToken)
    {
        var url = $"https://thumbnails.libretro.com/{Uri.EscapeDataString(playlist)}/Named_Boxarts/";
        await NetworkSlots.WaitAsync(cancellationToken);
        try
        {
            using var response = await OutboundHttp.SendAsync(Client, new Uri(url), IsAllowedArtworkSource, cancellationToken);
            response.EnsureSuccessStatusCode();
            var html = await ReadTextBoundedAsync(response.Content, 32 * 1024 * 1024, cancellationToken);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match match in ArtworkLinkRegex().Matches(html))
            {
                var file = Uri.UnescapeDataString(WebUtility.HtmlDecode(match.Groups[1].Value));
                var key = Normalize(Path.GetFileNameWithoutExtension(file));
                if (key.Length > 2) result.TryAdd(key, file);
            }
            return result;
        }
        finally { NetworkSlots.Release(); }
    }

    private static Task<MemoryStream> DownloadAsync(string url, CancellationToken cancellationToken) =>
        DownloadAsync(Client, url, cancellationToken);

    internal static async Task<MemoryStream> DownloadAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        var uri = AllowedArtworkUri(url) ?? throw new ArtworkValidationException("Artwork source is not an allowed https host.");
        await NetworkSlots.WaitAsync(cancellationToken);
        try
        {
            using var response = await OutboundHttp.SendAsync(client, uri, IsAllowedArtworkSource, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > GameArtworkStore.MaximumBytes) throw new ArtworkValidationException("Remote artwork exceeds the 10 MiB limit.");
            var output = new MemoryStream();
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (output.Length + read > GameArtworkStore.MaximumBytes) throw new ArtworkValidationException("Remote artwork exceeds the 10 MiB limit.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            output.Position = 0;
            return output;
        }
        finally { NetworkSlots.Release(); }
    }

    private static async Task<string> ReadTextBoundedAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length && length > maximumBytes) throw new ArtworkValidationException("Remote artwork index exceeds its safety limit.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new ArtworkValidationException("Remote artwork index exceeds its safety limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    internal static string Normalize(string value) => NonAlphaNumericRegex().Replace(EditionNoiseRegex().Replace(CanonicalTitle(value), " ").ToLowerInvariant(), "");
    internal static string ArtworkLookupTitle(string value)
    {
        var searched = SearchTitle(value);
        var normalized = Normalize(searched);
        if (normalized.StartsWith("marioluigibowsersinsidestory", StringComparison.Ordinal))
            return "Mario & Luigi Bowser's Inside Story + Bowser Jr.'s Journey";
        return ArtworkLookupAliases.GetValueOrDefault(normalized, searched);
    }
    internal static bool IsLikelyMatch(string wanted, string candidate)
    {
        if (wanted == candidate) return true;
        if (wanted.Length < 8 || candidate.Length < 8) return false;
        return Similarity(wanted, candidate) >= 0.82d;
    }

    private static double Similarity(string left, string right) =>
        1d - (double)EditDistance(left, right) / Math.Max(left.Length, right.Length);

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var index = 0; index <= right.Length; index++) previous[index] = index;
        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var substitution = previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1);
                current[column] = Math.Min(Math.Min(previous[column] + 1, current[column - 1] + 1), substitution);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
    private static string SearchTitle(string value) => SeparatorRegex().Replace(EditionNoiseRegex().Replace(CanonicalTitle(value), " "), " ").Trim();
    private static string CanonicalTitle(string value)
    {
        var title = LeadingPlayStationSerialRegex().Replace(value.Trim(), "");
        title = BracketedSuffixRegex().Replace(title, " ").Trim();
        title = Switch2PackageSuffixRegex().Replace(title, "");
        return PlatformSuffixRegex().Replace(title, "").Replace("™", "").Replace("®", "").Trim();
    }

    [GeneratedRegex("href=\"([^\"]+\\.(?:png|jpg|jpeg|webp))\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtworkLinkRegex();
    [GeneratedRegex("[\\(\\[].*?[\\)\\]]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedSuffixRegex();
    [GeneratedRegex(@"^(?:CUSA|PPSA)\d{5}\s*[-–—_:]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingPlayStationSerialRegex();
    [GeneratedRegex(@"\s+Switch\s+2(?:\s+Edition)?\s+NUP\s+Base\s+Game$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Switch2PackageSuffixRegex();
    [GeneratedRegex("\\s+(?:PS[2345]|PSP|PSV|PS Vita|Switch|NDS|PC)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlatformSuffixRegex();
    [GeneratedRegex("\\b(?:complete|deluxe|ultimate|definitive|standard|gold|collector'?s?|game of the year|goty|edition|incl(?:uding)? dlc|dlc unlocker|ce|usa|eur|europe|ntsc-u|clean|multi\\d*)\\b|\\b(?:NDS|PSV|PSP)-[a-z0-9]+\\b|\\bv\\d+(?:[ ._]\\d+)*|\\b(?:PPSA|CUSA)\\d+.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditionNoiseRegex();
    [GeneratedRegex("\\s*[-–—_:]+\\s*", RegexOptions.CultureInvariant)]
    private static partial Regex SeparatorRegex();
    [GeneratedRegex("[^a-z0-9]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphaNumericRegex();
}
