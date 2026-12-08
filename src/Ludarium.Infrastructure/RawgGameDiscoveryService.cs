using System.Text.Json;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

public sealed class RawgGameDiscoveryService(HttpClient client, string? apiKey) : IGameDiscoveryService
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    public bool Configured => !string.IsNullOrWhiteSpace(apiKey);
    public async Task<GameDiscoveryResponse> SearchAsync(string query, CancellationToken ct)
    {
        if (!Configured) return new(false, "RAWG", [], "Set RAWG_API_KEY to enable optional online discovery.");
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2) return new(true, "RAWG", []);
        using var response = await client.GetAsync($"https://api.rawg.io/api/games?key={Uri.EscapeDataString(apiKey!)}&search={Uri.EscapeDataString(query.Trim())}&search_exact=true&page_size=8", HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes) throw new InvalidDataException("RAWG response exceeds the 2 MiB safety limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var bounded = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (bounded.Length + read > MaximumResponseBytes) throw new InvalidDataException("RAWG response exceeds the 2 MiB safety limit.");
            await bounded.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        bounded.Position = 0;
        using var json = await JsonDocument.ParseAsync(bounded, cancellationToken: ct);
        var results = new List<GameDiscoveryResult>();
        foreach (var game in json.RootElement.GetProperty("results").EnumerateArray())
        {
            var platform = game.TryGetProperty("platforms", out var ps) && ps.GetArrayLength() > 0 ? NormalizePlatform(ps[0].GetProperty("platform").GetProperty("slug").GetString()) : null;
            DateTimeOffset? released = game.TryGetProperty("released", out var rd) && DateTimeOffset.TryParse(rd.GetString(), out var date) ? date : null;
            results.Add(new("RAWG", game.GetProperty("id").ToString(), game.GetProperty("name").GetString() ?? "Unknown game", platform, released,
                game.TryGetProperty("background_image", out var image) && image.ValueKind == JsonValueKind.String ? image.GetString() : null,
                game.TryGetProperty("slug", out var slug) ? $"https://rawg.io/games/{slug.GetString()}" : null));
        }
        return new(true, "RAWG", results);
    }

    private static string? NormalizePlatform(string? value) => value switch
    {
        "pc" => "windows",
        "playstation" => "psx",
        "playstation2" => "ps2",
        "playstation3" => "ps3",
        "playstation4" => "ps4",
        "playstation5" => "ps5",
        "psp" => "psp",
        "ps-vita" => "psvita",
        "nes" => "nes",
        "snes" => "snes",
        "nintendo-64" => "n64",
        "game-boy" => "gb",
        "game-boy-color" => "gbc",
        "game-boy-advance" => "gba",
        "nintendo-ds" => "nds",
        "nintendo-3ds" => "3ds",
        "gamecube" => "gamecube",
        "wii" => "wii",
        "nintendo-switch" => "switch",
        "nintendo-switch-2" => "switch2",
        _ => null
    };
}
