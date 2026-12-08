using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed record MetadataEnrichmentResult(int Games, int Matched, int ClaimsAdded, int Unmatched,
    ProviderHubResult? ProviderHub = null, string? LaunchBoxError = null);

public sealed class GameMetadataEnricher(ILudariumStore store, GameArtworkStore artworkStore, IGameProviderHub providerHub)
{
    private static readonly HttpClient Client = OutboundHttp.CreateClient(TimeSpan.FromSeconds(30));
    private static readonly Uri CatalogUri = new("https://gamesdb.launchbox-app.com/Metadata.zip");
    private static readonly Guid SnapshotId = Guid.Parse("9871a5d1-5c0c-4ad0-8e59-6c94339073cb");
    private const long MaximumArchiveBytes = 128L * 1024 * 1024;

    public async Task<MetadataEnrichmentResult> EnrichAsync(IReadOnlyList<Game> games, IReadOnlyList<Release> releases,
        CancellationToken ct, Func<int, int, Task>? progress = null)
    {
        MetadataEnrichmentResult launchBox;
        try
        {
            launchBox = await EnrichLaunchBoxAsync(games, releases,
                progress is null ? null : (completed, total) => progress(completed, checked(total * 2)), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            launchBox = new(games.Count, 0, 0, games.Count, LaunchBoxError: exception.Message);
        }
        var providerResult = await providerHub.EnrichAsync(games, releases, ct,
            progress is null ? null : (completed, total) => progress(checked(total + completed), checked(total * 2)));
        return launchBox with { ProviderHub = providerResult };
    }

    private async Task<MetadataEnrichmentResult> EnrichLaunchBoxAsync(IReadOnlyList<Game> games, IReadOnlyList<Release> releases,
        Func<int, int, Task>? progress, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetDirectoryName(artworkStore.DirectoryPath)!, "catalogs");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "launchbox-metadata.zip");
        string? etag = null;
        string? refreshError = null;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length is < 1_000_000 or > MaximumArchiveBytes || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7))
            {
                try { etag = await DownloadAsync(path, ct); }
                catch (Exception exception) when (exception is not OperationCanceledException && IsUsableSnapshot(path))
                {
                    // A failed refresh must not discard the last-known-good, app-owned snapshot.
                    refreshError = exception.Message;
                }
            }
            var hash = await HashAsync(path, ct);
            var matched = await ImportAsync(path, games, releases, progress, ct);
            var now = DateTimeOffset.UtcNow;
            await store.UpsertProviderSnapshotAsync(new(SnapshotId, "LaunchBox", hash[..12],
                refreshError is null ? "Ready" : "Degraded", etag, hash,
                now, refreshError is null ? now.AddDays(7) : now, now, refreshError), ct);
            return matched;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var existing = (await store.ListProviderSnapshotsAsync(ct)).FirstOrDefault(item => item.Provider == "LaunchBox");
            var now = DateTimeOffset.UtcNow;
            await store.UpsertProviderSnapshotAsync(existing is null
                ? new(SnapshotId, "LaunchBox", "unavailable", "Offline", etag, new string('0', 64), now, now, null, exception.Message)
                : existing with { State = "Degraded", Error = exception.Message, ExpiresAt = now }, ct);
            throw;
        }
    }

    private static bool IsUsableSnapshot(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is >= 1_000_000 and <= MaximumArchiveBytes;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private async Task<MetadataEnrichmentResult> ImportAsync(string path, IReadOnlyList<Game> games,
        IReadOnlyList<Release> releases, Func<int, int, Task>? progress, CancellationToken ct)
    {
        var platforms = releases.GroupBy(item => item.GameId).ToDictionary(group => group.Key,
            group => group.Select(item => LaunchBoxPlatform(item.Platform)).Where(item => item is not null).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var wanted = games.GroupBy(game => GameArtworkEnricher.Normalize(game.Title)).ToDictionary(group => group.Key, group => group.ToArray());
        var matchedIds = new HashSet<Guid>();
        var claims = 0;
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry("Metadata.xml") ?? throw new InvalidDataException("LaunchBox metadata entry is missing.");
        if (entry.Length > 650L * 1024 * 1024 || entry.CompressedLength == 0 || entry.Length / entry.CompressedLength > 20)
            throw new InvalidDataException("LaunchBox metadata exceeds its decompression safety limits.");
        await using var input = entry.Open();
        using var reader = XmlReader.Create(input, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        while (await reader.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "Game") continue;
            using var subtree = reader.ReadSubtree();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (subtree.Read())
            {
                if (subtree.NodeType != XmlNodeType.Element || !SupportedElement(subtree.Name)) continue;
                values[subtree.Name] = subtree.ReadElementContentAsString();
            }
            if (!values.TryGetValue("Name", out var name) || !values.TryGetValue("Platform", out var platform) ||
                !wanted.TryGetValue(GameArtworkEnricher.Normalize(name), out var candidates)) continue;
            var game = candidates.FirstOrDefault(candidate => platforms.GetValueOrDefault(candidate.Id)?.Contains(platform) == true);
            if (game is null || !matchedIds.Add(game.Id)) continue;
            foreach (var mapping in FieldMappings)
            {
                if (!values.TryGetValue(mapping.Key, out var value) || string.IsNullOrWhiteSpace(value)) continue;
                var externalId = values.GetValueOrDefault("DatabaseID") ?? name;
                var claimId = DeterministicGuid($"launchbox|{externalId}|{game.Id:N}|{mapping.Value}");
                await store.AddClaimAsync(new(claimId, "Game", game.Id, mapping.Value, value.Trim(), "ProviderSnapshot",
                    $"LaunchBox:{externalId}", Confidence.High,
                    [new Evidence("metadata.provider", mapping.Key, "LaunchBox", "1", Confidence.High, DateTimeOffset.UtcNow)],
                    false, DateTimeOffset.UtcNow), ct);
                claims++;
            }
            if (progress is not null) await progress(matchedIds.Count, games.Count);
        }
        if (progress is not null) await progress(games.Count, games.Count);
        return new(games.Count, matchedIds.Count, claims, games.Count - matchedIds.Count);
    }

    private static readonly Dictionary<string, string> FieldMappings = new()
    {
        ["Name"] = "officialTitle",
        ["AlternateNames"] = "alternateTitles",
        ["Overview"] = "description",
        ["ReleaseDate"] = "releaseDate",
        ["Developer"] = "developer",
        ["Publisher"] = "publisher",
        ["Genres"] = "genre",
        ["MaxPlayers"] = "players",
        ["Region"] = "region",
        ["Series"] = "franchise",
        ["Version"] = "edition"
    };

    private static bool SupportedElement(string name) => name == "DatabaseID" || name == "Platform" || FieldMappings.ContainsKey(name);
    private static string? LaunchBoxPlatform(string? platform) => platform switch
    {
        "windows" => "Windows",
        "ps5" => "Sony Playstation 5",
        "ps4" => "Sony Playstation 4",
        "psvita" => "Sony Playstation Vita",
        "psp" => "Sony PSP",
        "ps2" => "Sony Playstation 2",
        "psx" => "Sony Playstation",
        "switch" => "Nintendo Switch",
        "switch2" => "Nintendo Switch 2",
        "wii" => "Nintendo Wii",
        "3ds" => "Nintendo 3DS",
        "nds" => "Nintendo DS",
        "n64" => "Nintendo 64",
        "gba" => "Nintendo Game Boy Advance",
        "gbc" => "Nintendo Game Boy Color",
        "gb" => "Nintendo Game Boy",
        "snes" => "Super Nintendo Entertainment System",
        "nes" => "Nintendo Entertainment System",
        _ => null
    };

    private static async Task<string?> DownloadAsync(string destination, CancellationToken ct)
    {
        var temporary = destination + ".metadata-" + Guid.NewGuid().ToString("N");
        try
        {
            using var response = await OutboundHttp.SendAsync(Client, CatalogUri,
                uri => OutboundHttp.IsHttpsHost(uri, [CatalogUri.Host]), ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumArchiveBytes) throw new InvalidDataException("Metadata catalog exceeds 128 MiB.");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct); if (read == 0) break;
                if (output.Length + read > MaximumArchiveBytes) throw new InvalidDataException("Metadata catalog exceeds 128 MiB.");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            await output.FlushAsync(ct); File.Move(temporary, destination, true);
            return response.Headers.ETag?.Tag;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
}
