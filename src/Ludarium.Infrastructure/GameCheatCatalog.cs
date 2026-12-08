using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

public sealed record GameCheat(string Name, string Code);
public sealed record GameCheatSet(bool Available, string State, string Message, string Source,
    string Version, IReadOnlyList<GameCheat> Cheats);
public sealed record GameCheatCatalogStatus(bool Cached, string Source, string Version,
    int IndexedFiles, DateTimeOffset? UpdatedAt);

/// <summary>
/// A bounded, app-owned index of the CC-BY-SA Libretro cheat database. Matching is deliberately
/// exact after title normalization; regional ambiguity returns no codes instead of guessing.
/// </summary>
public sealed partial class GameCheatCatalog : IDisposable
{
    public const string Source = "Libretro Database";
    public const string Version = "v1.21.1";
    public const string Commit = "ccb2dca5d04b0a44aa0a6eb7489a71bfc66419a8";
    public static readonly IReadOnlyList<string> BrowserPlatforms =
        ["nes", "snes", "gb", "gbc", "gba", "n64", "nds", "psx"];
    private const int MaximumIndexBytes = 16 * 1024 * 1024;
    private const int MaximumCheatBytes = 1024 * 1024;
    private readonly string root;
    private readonly string indexPath;
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private IReadOnlyList<CheatIndexEntry>? index;

    private static readonly Dictionary<string, string> PlatformFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nes"] = "Nintendo - Nintendo Entertainment System",
        ["snes"] = "Nintendo - Super Nintendo Entertainment System",
        ["gb"] = "Nintendo - Game Boy",
        ["gbc"] = "Nintendo - Game Boy Color",
        ["gba"] = "Nintendo - Game Boy Advance",
        ["n64"] = "Nintendo - Nintendo 64",
        ["nds"] = "Nintendo - Nintendo DS",
        ["psx"] = "Sony - PlayStation"
    };

    public GameCheatCatalog(string root, HttpClient? client = null)
    {
        this.root = Path.GetFullPath(root);
        indexPath = Path.Combine(this.root, $"libretro-{Version}-{Commit[..12]}.json");
        ownsClient = client is null;
        this.client = client ?? new HttpClient(OutboundHttp.CreateHandler())
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        this.client.DefaultRequestHeaders.UserAgent.ParseAdd(ReleaseIdentity.UserAgent);
    }

    public async Task<GameCheatCatalogStatus> StatusAsync(CancellationToken ct)
    {
        var entries = await LoadIndexAsync(false, ct);
        return new(File.Exists(indexPath), Source, Version, entries?.Count ?? 0,
            File.Exists(indexPath) ? File.GetLastWriteTimeUtc(indexPath) : null);
    }

    public async Task<GameCheatCatalogStatus> RefreshAsync(CancellationToken ct)
    {
        await LoadIndexAsync(true, ct);
        return await StatusAsync(ct);
    }

    public async Task<GameCheatSet> FindAsync(string title, string platform, CancellationToken ct)
    {
        if (!PlatformFolders.TryGetValue(platform, out var folder))
            return Unavailable("UnsupportedPlatform", "Automatic cheats are not integrated for this player yet.");
        IReadOnlyList<CheatIndexEntry> entries;
        try
        {
            entries = await LoadIndexAsync(false, ct) ?? await LoadIndexAsync(true, ct) ?? [];
        }
        catch (Exception exception) when (IsSourceFailure(exception, ct))
        {
            return Unavailable("SourceUnavailable", "The Libretro cheat database could not be reached.");
        }
        var wanted = GameArtworkEnricher.Normalize(title);
        var matches = entries.Where(entry => entry.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) &&
            GameArtworkEnricher.Normalize(Path.GetFileNameWithoutExtension(entry.Path)).Equals(wanted, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
            return Unavailable("NotFound", "No exact title match exists in the cached Libretro cheat database.");
        if (matches.Length > 1)
            return Unavailable("Ambiguous", "Multiple regional cheat files match this title; Ludarium will not guess.");

        var entry = matches[0];
        var cachePath = Path.Combine(root, "files", entry.Sha + ".cht");
        try
        {
            if (!File.Exists(cachePath)) await DownloadCheatAsync(entry, cachePath, ct);
        }
        catch (Exception exception) when (IsSourceFailure(exception, ct))
        {
            return Unavailable("SourceUnavailable", "The Libretro cheat database could not be reached.");
        }
        var length = new FileInfo(cachePath).Length;
        if (length is <= 0 or > MaximumCheatBytes)
            return Unavailable("Invalid", "The matched cheat file failed its bounded size check.");
        var cheats = Parse(await File.ReadAllTextAsync(cachePath, ct));
        return cheats.Count == 0
            ? Unavailable("Empty", "The matched cheat file did not contain usable codes.")
            : new(true, "Available", $"{cheats.Count} cheats matched by exact platform and title.", Source, Version, cheats);
    }

    /// <summary>Cheats are optional, and Ludarium works offline, so a failing source only means no cheats.</summary>
    private static bool IsSourceFailure(Exception exception, CancellationToken ct) =>
        exception is HttpRequestException or InvalidDataException or JsonException ||
        (exception is OperationCanceledException && !ct.IsCancellationRequested);

    public static IReadOnlyList<GameCheat> Parse(string content)
    {
        var descriptions = new Dictionary<int, string>();
        var codes = new Dictionary<int, string>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = CheatLine().Match(line.Trim());
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var number) || number is < 0 or >= 1000) continue;
            var value = match.Groups[3].Value.Trim();
            if (match.Groups[2].Value == "desc" && value.Length is > 0 and <= 200) descriptions[number] = value;
            if (match.Groups[2].Value == "code" && value.Length is > 0 and <= 8192) codes[number] = value;
        }
        return descriptions.Keys.Intersect(codes.Keys).Order().Take(500)
            .Select(number => new GameCheat(descriptions[number], codes[number])).ToArray();
    }

    private async Task<IReadOnlyList<CheatIndexEntry>?> LoadIndexAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && index is not null) return index;
        await refreshGate.WaitAsync(ct);
        try
        {
            if (!refresh && index is not null) return index;
            Directory.CreateDirectory(root);
            if (!refresh && !File.Exists(indexPath)) return null;
            if (refresh) await DownloadIndexAsync(ct);
            await using var stream = File.OpenRead(indexPath);
            index = await JsonSerializer.DeserializeAsync<CheatIndexEntry[]>(stream, cancellationToken: ct) ?? [];
            return index;
        }
        finally { refreshGate.Release(); }
    }

    private async Task DownloadIndexAsync(CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/libretro/libretro-database/git/trees/{Commit}?recursive=1";
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("The pinned Libretro cheat index is unavailable.");
        if (response.Content.Headers.ContentLength is > MaximumIndexBytes) throw new InvalidDataException("The cheat index exceeds its size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (output.Length + read > MaximumIndexBytes) throw new InvalidDataException("The cheat index exceeds its size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        output.Position = 0;
        using var document = await JsonDocument.ParseAsync(output, cancellationToken: ct);
        var rootElement = document.RootElement;
        if (!rootElement.GetProperty("sha").GetString()!.Equals(Commit, StringComparison.OrdinalIgnoreCase) ||
            rootElement.GetProperty("truncated").GetBoolean())
            throw new InvalidDataException("The cheat index did not match the pinned complete Git tree.");
        var allowedFolders = PlatformFolders.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<CheatIndexEntry>();
        foreach (var item in rootElement.GetProperty("tree").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "blob" || item.GetProperty("size").GetInt64() is <= 0 or > MaximumCheatBytes) continue;
            var path = item.GetProperty("path").GetString() ?? "";
            var parts = path.Split('/');
            if (parts.Length != 3 || parts[0] != "cht" || !allowedFolders.Contains(parts[1]) ||
                !parts[2].EndsWith(".cht", StringComparison.OrdinalIgnoreCase)) continue;
            var sha = item.GetProperty("sha").GetString() ?? "";
            if (sha.Length == 40 && sha.All(Uri.IsHexDigit)) entries.Add(new(parts[1], path, sha.ToLowerInvariant()));
        }
        if (entries.Count < 100) throw new InvalidDataException("The pinned cheat index did not contain the expected platform coverage.");
        var temporary = indexPath + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(entries), ct);
            File.Move(temporary, indexPath, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        index = entries;
    }

    private async Task DownloadCheatAsync(CheatIndexEntry entry, string destination, CancellationToken ct)
    {
        var encoded = string.Join('/', entry.Path.Split('/').Select(Uri.EscapeDataString));
        using var response = await client.GetAsync($"https://raw.githubusercontent.com/libretro/libretro-database/{Commit}/{encoded}",
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("The matched cheat file is unavailable.");
        if (response.Content.Headers.ContentLength is > MaximumCheatBytes) throw new InvalidDataException("The cheat file exceeds its size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + ".tmp";
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                var buffer = new byte[32 * 1024];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    if (output.Length + read > MaximumCheatBytes) throw new InvalidDataException("The cheat file exceeds its size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            File.Move(temporary, destination, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static GameCheatSet Unavailable(string state, string message) =>
        new(false, state, message, Source, Version, []);

    private sealed record CheatIndexEntry(string Folder, string Path, string Sha);

    public void Dispose()
    {
        refreshGate.Dispose();
        if (ownsClient) client.Dispose();
    }

    [GeneratedRegex("^cheat(\\d+)_(desc|code)\\s*=\\s*\"(.*)\"$", RegexOptions.CultureInvariant)]
    private static partial Regex CheatLine();
}
