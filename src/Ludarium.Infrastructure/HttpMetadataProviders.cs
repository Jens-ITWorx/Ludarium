using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed class IgdbMetadataProvider(HttpClient client, string? clientId, string? clientSecret) : IGameMetadataProvider
{
    private static readonly SemaphoreSlim TokenLock = new(1, 1);
    private string? accessToken;
    private DateTimeOffset tokenExpiresAt;

    public ProviderDescriptor Describe()
    {
        var configured = !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);
        return new("igdb", "IGDB", configured, configured ? "Ready" : "Not configured",
            ["metadata", "artwork"], true, "https://api-docs.igdb.com/",
            configured ? null : "Set IGDB_CLIENT_ID and IGDB_CLIENT_SECRET to enable this provider.");
    }

    public async Task<ProviderGameResult?> EnrichAsync(Game game, Release? release, CancellationToken cancellationToken)
    {
        if (!Describe().Configured) return null;
        var token = await GetTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.igdb.com/v4/games");
        request.Headers.Add("Client-ID", clientId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var title = game.Title.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        request.Content = new StringContent($"search \"{title}\"; fields id,name,summary,first_release_date,genres.name,involved_companies.company.name,involved_companies.developer,involved_companies.publisher,franchises.name,cover.image_id,platforms.slug,platforms.name; limit 8;", Encoding.UTF8, "text/plain");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await ProviderHttp.ReadTextAsync(response.Content, 2 * 1024 * 1024, cancellationToken);
        return Parse(json, game, release);
    }

    internal static ProviderGameResult? Parse(string json, Game game, Release? release)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
        var exact = document.RootElement.EnumerateArray()
            .Where(item => ProviderText.Normalize(ProviderJson.String(item, "name")) == ProviderText.Normalize(game.Title))
            .ToArray();
        if (exact.Length == 0) return null;
        var platform = ProviderText.NormalizePlatform(release?.Platform);
        var matches = platform is null ? exact : exact.Where(item => ProviderJson.Array(item, "platforms")
            .Any(value => ProviderText.PlatformMatches(platform, ProviderJson.String(value, "slug"), ProviderJson.String(value, "name")))).ToArray();
        var selected = matches.Length == 1 ? matches[0] : exact.Length == 1 ? exact[0] : default;
        if (selected.ValueKind == JsonValueKind.Undefined) return null;
        var externalId = ProviderJson.Int(selected, "id")?.ToString(CultureInfo.InvariantCulture) ?? game.Title;
        var fields = new List<MetadataFieldCandidate>();
        Add(fields, "officialTitle", ProviderJson.String(selected, "name"), externalId);
        Add(fields, "description", ProviderJson.String(selected, "summary"), externalId);
        if (ProviderJson.Long(selected, "first_release_date") is { } timestamp)
            Add(fields, "releaseDate", DateTimeOffset.FromUnixTimeSeconds(timestamp).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), externalId);
        Add(fields, "genre", JoinNames(selected, "genres"), externalId);
        Add(fields, "franchise", JoinNames(selected, "franchises"), externalId);
        var companies = ProviderJson.Array(selected, "involved_companies");
        Add(fields, "developer", JoinCompanies(companies, "developer"), externalId);
        Add(fields, "publisher", JoinCompanies(companies, "publisher"), externalId);
        var artwork = new List<ProviderArtworkCandidate>();
        if (ProviderJson.Object(selected, "cover") is { } cover && ProviderJson.String(cover, "image_id") is { Length: > 0 } imageId)
            artwork.Add(new($"https://images.igdb.com/igdb/image/upload/t_cover_big_2x/{Uri.EscapeDataString(imageId)}.jpg",
                "box-front", "IGDB", externalId, Confidence.High));
        return new("IGDB", externalId, ProviderJson.String(selected, "name") ?? game.Title,
            release?.Platform, fields, artwork);
    }

    private async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (accessToken is not null && tokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return accessToken;
        await TokenLock.WaitAsync(cancellationToken);
        try
        {
            if (accessToken is not null && tokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return accessToken;
            var uri = $"https://id.twitch.tv/oauth2/token?client_id={Uri.EscapeDataString(clientId!)}&client_secret={Uri.EscapeDataString(clientSecret!)}&grant_type=client_credentials";
            using var response = await client.PostAsync(uri, new ByteArrayContent([]), cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await ProviderHttp.ReadTextAsync(response.Content, 64 * 1024, cancellationToken);
            using var document = JsonDocument.Parse(json);
            accessToken = ProviderJson.String(document.RootElement, "access_token")
                ?? throw new InvalidDataException("IGDB token response did not contain an access token.");
            var lifetime = ProviderJson.Int(document.RootElement, "expires_in") ?? 3600;
            tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, lifetime));
            return accessToken;
        }
        finally { TokenLock.Release(); }
    }

    private static string? JoinNames(JsonElement item, string property) => Join(ProviderJson.Array(item, property)
        .Select(value => ProviderJson.String(value, "name")));
    private static string? JoinCompanies(IEnumerable<JsonElement> items, string role) => Join(items
        .Where(item => ProviderJson.Bool(item, role) == true)
        .Select(item => ProviderJson.Object(item, "company") is { } company ? ProviderJson.String(company, "name") : null));
    private static string? Join(IEnumerable<string?> values)
    {
        var result = string.Join(", ", values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
        return result.Length == 0 ? null : result;
    }
    private static void Add(List<MetadataFieldCandidate> fields, string field, string? value, string externalId)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(field, value.Trim(), "IGDB", externalId, Confidence.High, "v4"));
    }
}

public sealed class MobyGamesMetadataProvider(HttpClient client, string? apiKey) : IGameMetadataProvider
{
    public ProviderDescriptor Describe()
    {
        var configured = !string.IsNullOrWhiteSpace(apiKey);
        return new("mobygames", "MobyGames", configured, configured ? "Ready" : "Not configured",
            ["metadata", "artwork"], true, "https://www.mobygames.com/info/api/",
            configured ? null : "Set MOBYGAMES_API_KEY to enable this provider.");
    }

    public async Task<ProviderGameResult?> EnrichAsync(Game game, Release? release, CancellationToken cancellationToken)
    {
        if (!Describe().Configured) return null;
        var uri = $"https://api.mobygames.com/v1/games?api_key={Uri.EscapeDataString(apiKey!)}&title={Uri.EscapeDataString(game.Title)}&format=normal&limit=10";
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await ProviderHttp.ReadTextAsync(response.Content, 4 * 1024 * 1024, cancellationToken);
        return Parse(json, game, release);
    }

    internal static ProviderGameResult? Parse(string json, Game game, Release? release)
    {
        using var document = JsonDocument.Parse(json);
        var games = ProviderJson.Array(document.RootElement, "games")
            .Where(item => ProviderText.Normalize(ProviderJson.String(item, "title")) == ProviderText.Normalize(game.Title)).ToArray();
        if (games.Length == 0) return null;
        var platform = ProviderText.NormalizePlatform(release?.Platform);
        var matches = platform is null ? games : games.Where(item => ProviderJson.Array(item, "platforms")
            .Any(value => ProviderText.PlatformMatches(platform, ProviderJson.String(value, "platform_name"), ProviderJson.String(value, "platform")))).ToArray();
        var selected = matches.Length == 1 ? matches[0] : games.Length == 1 ? games[0] : default;
        if (selected.ValueKind == JsonValueKind.Undefined) return null;
        var externalId = ProviderJson.Int(selected, "game_id")?.ToString(CultureInfo.InvariantCulture) ?? game.Title;
        var fields = new List<MetadataFieldCandidate>();
        Add(fields, "officialTitle", ProviderJson.String(selected, "title"), externalId);
        Add(fields, "description", ProviderJson.String(selected, "description"), externalId);
        var genres = string.Join(", ", ProviderJson.Array(selected, "genres").Select(item =>
            ProviderJson.String(item, "genre_name") ?? ProviderJson.String(item, "name")).Where(value => !string.IsNullOrWhiteSpace(value)));
        Add(fields, "genre", genres, externalId);
        var artwork = new List<ProviderArtworkCandidate>();
        var cover = ProviderJson.String(selected, "sample_cover") ?? ProviderJson.String(selected, "cover_url");
        if (Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) && coverUri.Scheme == Uri.UriSchemeHttps)
            artwork.Add(new(cover, "box-front", "MobyGames", externalId, Confidence.High));
        return new("MobyGames", externalId, ProviderJson.String(selected, "title") ?? game.Title,
            release?.Platform, fields, artwork);
    }

    private static void Add(List<MetadataFieldCandidate> fields, string field, string? value, string externalId)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(field, value.Trim(), "MobyGames", externalId, Confidence.High, "v1"));
    }
}

public sealed class ScreenScraperMetadataProvider(
    HttpClient client,
    string? developerId,
    string? developerPassword,
    string? softwareName,
    string? userName,
    string? userPassword) : IGameMetadataProvider
{
    private static readonly Dictionary<string, int> SystemIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["genesis"] = 1,
        ["master-system"] = 2,
        ["nes"] = 3,
        ["snes"] = 4,
        ["gba"] = 12,
        ["gbc"] = 10,
        ["gb"] = 9,
        ["n64"] = 14,
        ["gamecube"] = 13,
        ["nds"] = 15,
        ["3ds"] = 17,
        ["dreamcast"] = 23,
        ["saturn"] = 22,
        ["game-gear"] = 21,
        ["psx"] = 57,
        ["ps2"] = 58,
        ["psp"] = 61,
        ["atari-2600"] = 26,
        ["arcade"] = 75
    };

    public ProviderDescriptor Describe()
    {
        var configured = !string.IsNullOrWhiteSpace(developerId) && !string.IsNullOrWhiteSpace(developerPassword)
            && !string.IsNullOrWhiteSpace(softwareName);
        return new("screenscraper", "ScreenScraper", configured, configured ? "Ready" : "Not configured",
            ["metadata", "artwork"], true, "https://www.screenscraper.fr/webapi2.php",
            configured ? null : "Set SCREENSCRAPER_DEVID, SCREENSCRAPER_DEVPASSWORD and SCREENSCRAPER_SOFTNAME.");
    }

    public async Task<ProviderGameResult?> EnrichAsync(Game game, Release? release, CancellationToken cancellationToken)
    {
        if (!Describe().Configured || !SystemIds.TryGetValue(ProviderText.NormalizePlatform(release?.Platform) ?? "", out var systemId)) return null;
        var query = new Dictionary<string, string?>
        {
            ["devid"] = developerId,
            ["devpassword"] = developerPassword,
            ["softname"] = softwareName,
            ["ssid"] = userName,
            ["sspassword"] = userPassword,
            ["output"] = "xml",
            ["romnom"] = game.Title,
            ["systemeid"] = systemId.ToString(CultureInfo.InvariantCulture)
        };
        var uri = "https://www.screenscraper.fr/api2/jeuInfos.php?" + string.Join("&", query
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value!)}"));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var xml = await ProviderHttp.ReadTextAsync(response.Content, 4 * 1024 * 1024, cancellationToken);
        return Parse(xml, game, release);
    }

    internal static ProviderGameResult? Parse(string xml, Game game, Release? release)
    {
        var document = new XmlDocument { XmlResolver = null };
        using var textReader = new StringReader(xml);
        using var reader = XmlReader.Create(textReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        document.Load(reader);
        var node = document.SelectSingleNode("//jeu");
        if (node is null) return null;
        var names = node.SelectNodes("noms/nom")?.Cast<XmlNode>().Select(item => item.InnerText.Trim()).Where(item => item.Length > 0).ToArray() ?? [];
        var title = names.FirstOrDefault(item => ProviderText.Normalize(item) == ProviderText.Normalize(game.Title));
        if (title is null) return null;
        var externalId = node.Attributes?["id"]?.Value ?? title;
        var fields = new List<MetadataFieldCandidate>();
        Add(fields, "officialTitle", title, externalId);
        Add(fields, "alternateTitles", string.Join(", ", names.Where(item => !item.Equals(title, StringComparison.OrdinalIgnoreCase))), externalId);
        Add(fields, "description", PreferredText(node, "synopsis/synopsis"), externalId);
        Add(fields, "genre", PreferredText(node, "genres/genre/noms/nom"), externalId);
        Add(fields, "developer", node.SelectSingleNode("developpeur")?.InnerText, externalId);
        Add(fields, "publisher", node.SelectSingleNode("editeur")?.InnerText, externalId);
        Add(fields, "players", node.SelectSingleNode("joueurs")?.InnerText, externalId);
        Add(fields, "releaseDate", PreferredText(node, "dates/date"), externalId);
        var artwork = new List<ProviderArtworkCandidate>();
        var mediaNodes = node.SelectNodes("medias/media");
        if (mediaNodes is not null)
        {
            foreach (XmlNode media in mediaNodes)
            {
                var type = media.Attributes?["type"]?.Value;
                var url = media.InnerText.Trim();
                if (type is "box-2D" or "box-3D" && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps)
                {
                    artwork.Add(new(url, "box-front", "ScreenScraper", externalId, Confidence.High));
                    break;
                }
            }
        }
        return new("ScreenScraper", externalId, title, release?.Platform, fields, artwork);
    }

    private static string? PreferredText(XmlNode node, string path)
    {
        var values = node.SelectNodes(path)?.Cast<XmlNode>().ToArray() ?? [];
        return values.FirstOrDefault(item => item.Attributes?["langue"]?.Value is "en" or "fr")?.InnerText
            ?? values.FirstOrDefault()?.InnerText;
    }
    private static void Add(List<MetadataFieldCandidate> fields, string field, string? value, string externalId)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(field, value.Trim(), "ScreenScraper", externalId, Confidence.High, "api2"));
    }

}

public sealed class RetroAchievementsMetadataProvider(HttpClient client, string? apiKey, string? userName) : IGameMetadataProvider
{
    private readonly ConcurrentDictionary<int, Task<IReadOnlyList<RetroGame>>> gameLists = new();
    private static readonly Dictionary<string, int> SystemIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["genesis"] = 1,
        ["n64"] = 2,
        ["snes"] = 3,
        ["gb"] = 4,
        ["gba"] = 5,
        ["gbc"] = 6,
        ["nes"] = 7,
        ["pc-engine"] = 8,
        ["sega-cd"] = 9,
        ["sega-32x"] = 10,
        ["master-system"] = 11,
        ["psx"] = 12,
        ["atari-lynx"] = 13,
        ["neo-geo-pocket"] = 14,
        ["game-gear"] = 15,
        ["gamecube"] = 16,
        ["atari-jaguar"] = 17,
        ["nds"] = 18,
        ["wii"] = 19,
        ["wii-u"] = 20,
        ["ps2"] = 21,
        ["xbox"] = 22,
        ["odyssey2"] = 23,
        ["pokemon-mini"] = 24,
        ["atari-2600"] = 25,
        ["dos"] = 26,
        ["arcade"] = 27,
        ["virtual-boy"] = 28,
        ["c64"] = 30,
        ["amiga"] = 35,
        ["atari-st"] = 36,
        ["saturn"] = 39,
        ["dreamcast"] = 40,
        ["psp"] = 41,
        ["3do"] = 43,
        ["colecovision"] = 44,
        ["intellivision"] = 45,
        ["vectrex"] = 46,
        ["pc-98"] = 48,
        ["pc-fx"] = 49,
        ["atari-5200"] = 50,
        ["atari-7800"] = 51,
        ["wonderswan"] = 53,
        ["neo-geo-cd"] = 56,
        ["zx-spectrum"] = 59
    };

    public ProviderDescriptor Describe()
    {
        var configured = !string.IsNullOrWhiteSpace(apiKey);
        return new("retroachievements", "RetroAchievements", configured, configured ? "Ready" : "Not configured",
            ["metadata", "artwork", "achievements"], true, "https://api-docs.retroachievements.org/",
            configured && string.IsNullOrWhiteSpace(userName)
                ? "Achievement definitions are enabled. Set RETROACHIEVEMENTS_USERNAME for personal unlock progress."
                : configured ? null : "Set RETROACHIEVEMENTS_API_KEY to enable this provider.");
    }

    public async Task<ProviderGameResult?> EnrichAsync(Game game, Release? release, CancellationToken cancellationToken)
    {
        if (!Describe().Configured || !SystemIds.TryGetValue(ProviderText.NormalizePlatform(release?.Platform) ?? "", out var systemId)) return null;
        var games = await gameLists.GetOrAdd(systemId, id => LoadGamesAsync(id, CancellationToken.None));
        cancellationToken.ThrowIfCancellationRequested();
        var matches = games.Where(item => ProviderText.Normalize(item.Title) == ProviderText.Normalize(game.Title)).ToArray();
        if (matches.Length != 1) return null;
        var match = matches[0];
        var endpoint = string.IsNullOrWhiteSpace(userName)
            ? $"API_GetGameExtended.php?i={match.Id}"
            : $"API_GetGameInfoAndUserProgress.php?g={match.Id}&u={Uri.EscapeDataString(userName)}";
        using var response = await client.GetAsync($"https://retroachievements.org/API/{endpoint}&y={Uri.EscapeDataString(apiKey!)}",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await ProviderHttp.ReadTextAsync(response.Content, 8 * 1024 * 1024, cancellationToken);
        return ParseDetails(json, game, release, match.Id);
    }

    internal static ProviderGameResult? ParseDetails(string json, Game game, Release? release, int expectedId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var id = ProviderJson.Int(root, "id") ?? ProviderJson.Int(root, "ID");
        if (id != expectedId) return null;
        var externalId = expectedId.ToString(CultureInfo.InvariantCulture);
        var title = ProviderJson.String(root, "title") ?? ProviderJson.String(root, "Title") ?? game.Title;
        if (ProviderText.Normalize(title) != ProviderText.Normalize(game.Title)) return null;
        var fields = new List<MetadataFieldCandidate>();
        Add(fields, "officialTitle", title, externalId);
        Add(fields, "developer", ProviderJson.String(root, "developer"), externalId);
        Add(fields, "publisher", ProviderJson.String(root, "publisher"), externalId);
        Add(fields, "genre", ProviderJson.String(root, "genre"), externalId);
        Add(fields, "releaseDate", ProviderJson.String(root, "released"), externalId);
        var artwork = new List<ProviderArtworkCandidate>();
        var box = ProviderJson.String(root, "imageBoxArt");
        if (box is { Length: > 0 }) artwork.Add(new(new Uri(new Uri("https://retroachievements.org"), box).AbsoluteUri,
            "box-front", "RetroAchievements", externalId, Confidence.High));
        var achievements = ParseAchievements(root, game.Id, externalId);
        return new("RetroAchievements", externalId, title, release?.Platform, fields, artwork, achievements);
    }

    private async Task<IReadOnlyList<RetroGame>> LoadGamesAsync(int systemId, CancellationToken cancellationToken)
    {
        var result = new List<RetroGame>();
        const int pageSize = 1000;
        for (var offset = 0; ; offset += pageSize)
        {
            var uri = $"https://retroachievements.org/API/API_GetGameList.php?i={systemId}&f=1&h=0&o={offset}&c={pageSize}&y={Uri.EscapeDataString(apiKey!)}";
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await ProviderHttp.ReadTextAsync(response.Content, 8 * 1024 * 1024, cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) break;
            var page = document.RootElement.EnumerateArray().Select(item => new RetroGame(
                ProviderJson.Int(item, "id") ?? 0, ProviderJson.String(item, "title") ?? ""))
                .Where(item => item.Id > 0 && item.Title.Length > 0).ToArray();
            result.AddRange(page);
            if (page.Length < pageSize) break;
        }
        return result;
    }

    private static GameAchievementProgress ParseAchievements(JsonElement root, Guid gameId, string externalId)
    {
        var items = new List<Achievement>();
        if (ProviderJson.Object(root, "achievements") is { } achievements)
        {
            foreach (var property in achievements.EnumerateObject())
            {
                var item = property.Value;
                var id = ProviderJson.Int(item, "id") ?? (int.TryParse(property.Name, out var parsed) ? parsed : 0);
                if (id <= 0) continue;
                var unlockedAtText = ProviderJson.String(item, "dateEarnedHardcore") ?? ProviderJson.String(item, "dateEarned");
                var unlockedAt = DateTimeOffset.TryParse(unlockedAtText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate)
                    ? parsedDate : (DateTimeOffset?)null;
                var badge = ProviderJson.String(item, "badgeName");
                items.Add(new(GameProviderHub.DeterministicGuid($"retroachievements|achievement|{id}"),
                    id.ToString(CultureInfo.InvariantCulture), ProviderJson.String(item, "title") ?? $"Achievement {id}",
                    ProviderJson.String(item, "description"), ProviderJson.Int(item, "points") ?? 0,
                    unlockedAt is not null, unlockedAt, badge is null ? null : $"https://media.retroachievements.org/Badge/{Uri.EscapeDataString(badge)}.png"));
            }
        }
        return new(gameId, "RetroAchievements", externalId, items.Count(item => item.Unlocked), items.Count,
            DateTimeOffset.UtcNow, items);
    }
    private static void Add(List<MetadataFieldCandidate> fields, string field, string? value, string externalId)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(field, value.Trim(), "RetroAchievements", externalId, Confidence.High, "web-api-v1"));
    }
    private sealed record RetroGame(int Id, string Title);
}

internal static class ProviderHttp
{
    public static async Task<string> ReadTextAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > 0 && content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException($"Provider response exceeds the {maximumBytes / 1024 / 1024} MiB safety limit.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new InvalidDataException("Provider response exceeds its safety limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }
}

internal static class ProviderText
{
    public static string Normalize(string? value) => GameArtworkEnricher.Normalize(value ?? "");
    public static string? NormalizePlatform(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = Normalize(value);
        return normalized switch
        {
            "mega drive" or "sega mega drive" or "sega genesis" => "genesis",
            "sega master system" => "master-system",
            "sega game gear" => "game-gear",
            "sony playstation" or "playstation" or "playstation 1" => "psx",
            "sony playstation 2" or "playstation 2" => "ps2",
            "sony psp" or "playstation portable" => "psp",
            "nintendo entertainment system" or "famicom" => "nes",
            "super nintendo entertainment system" or "super famicom" => "snes",
            "nintendo game boy" => "gb",
            "nintendo game boy color" => "gbc",
            "nintendo game boy advance" => "gba",
            "nintendo ds" => "nds",
            "nintendo 64" => "n64",
            "nintendo gamecube" => "gamecube",
            "commodore 64" => "c64",
            "ms dos" => "dos",
            _ => normalized.Replace(' ', '-')
        };
    }
    public static bool PlatformMatches(string normalized, params string?[] candidates) => candidates
        .Where(item => !string.IsNullOrWhiteSpace(item)).Select(NormalizePlatform).Any(item => item == normalized);
}

internal static class ProviderJson
{
    public static string? String(JsonElement item, string name)
    {
        if (!TryGet(item, name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
    }
    public static int? Int(JsonElement item, string name) => TryGet(item, name, out var value) && value.TryGetInt32(out var result) ? result : null;
    public static long? Long(JsonElement item, string name) => TryGet(item, name, out var value) && value.TryGetInt64(out var result) ? result : null;
    public static bool? Bool(JsonElement item, string name) => TryGet(item, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    public static JsonElement? Object(JsonElement item, string name) => TryGet(item, name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    public static IEnumerable<JsonElement> Array(JsonElement item, string name) => TryGet(item, name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];
    private static bool TryGet(JsonElement item, string name, out JsonElement value)
    {
        if (item.ValueKind == JsonValueKind.Object)
            foreach (var property in item.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }
}
