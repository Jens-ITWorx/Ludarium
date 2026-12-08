using System.Text;
using System.Text.Json;
using System.Xml;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed class GameCatalogExportService(
    ILudariumStore store,
    ILibraryExperienceStore experienceStore,
    string exportRoot) : IGameCatalogExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string exportRoot = Path.GetFullPath(exportRoot);

    public async Task<GameCatalogExportResult> CreateAsync(string format, CancellationToken cancellationToken)
    {
        var normalized = format.Trim().ToLowerInvariant() switch
        {
            "json" or "ludarium" => "json",
            "emulationstation" or "gamelist" or "xml" => "emulationstation",
            "pegasus" or "metadata.pegasus.txt" => "pegasus",
            _ => throw new ArgumentException("Format must be json, emulationstation or pegasus.", nameof(format))
        };
        Directory.CreateDirectory(exportRoot);
        var createdAt = DateTimeOffset.UtcNow;
        var stamp = createdAt.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        var fileName = normalized switch
        {
            "emulationstation" => $"gamelist-{stamp}.xml",
            "pegasus" => $"metadata.pegasus-{stamp}.txt",
            _ => $"game-catalog-{stamp}.json"
        };
        var path = ContainedPath(fileName);
        try
        {
            var count = normalized switch
            {
                "json" => await WriteJsonAsync(path, createdAt, cancellationToken),
                "emulationstation" => await WriteEmulationStationAsync(path, cancellationToken),
                _ => await WritePegasusAsync(path, cancellationToken)
            };
            return new(fileName, normalized, count, createdAt);
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    public Task<GameCatalogExportFile?> OpenAsync(string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName))
            return Task.FromResult<GameCatalogExportFile?>(null);
        var path = ContainedPath(fileName);
        if (!File.Exists(path)) return Task.FromResult<GameCatalogExportFile?>(null);
        var contentType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".xml" => "application/xml",
            _ => "text/plain; charset=utf-8"
        };
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<GameCatalogExportFile?>(new(stream, contentType, stream.Length, fileName));
    }

    private async Task<long> WriteJsonAsync(string path, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using var output = NewOutput(path);
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("schemaVersion", "1");
        writer.WriteString("applicationVersion", ReleaseIdentity.Version);
        writer.WriteString("createdAt", createdAt);
        writer.WriteBoolean("sourceLibraryMutated", false);
        writer.WriteStartArray("games");
        long count = 0;
        await foreach (var game in ReadGamesAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.WriteStartObject();
            writer.WritePropertyName("game"); JsonSerializer.Serialize(writer, game, JsonOptions);
            writer.WritePropertyName("releases"); JsonSerializer.Serialize(writer, await store.ListReleasesAsync(game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("claims"); JsonSerializer.Serialize(writer, await store.ListClaimsAsync("Game", game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("tags"); JsonSerializer.Serialize(writer, await experienceStore.ListGameTagsAsync(game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("state"); JsonSerializer.Serialize(writer, await experienceStore.GetGameUserStateAsync(game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("relations"); JsonSerializer.Serialize(writer, await experienceStore.ListGameRelationsAsync(game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("media"); JsonSerializer.Serialize(writer, await experienceStore.ListGameMediaAsync(game.Id, cancellationToken), JsonOptions);
            writer.WritePropertyName("achievements"); JsonSerializer.Serialize(writer, await experienceStore.GetAchievementProgressAsync(game.Id, cancellationToken), JsonOptions);
            writer.WriteEndObject();
            count++;
            if (count % 50 == 0) await writer.FlushAsync(cancellationToken);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken);
        return count;
    }

    private async Task<long> WriteEmulationStationAsync(string path, CancellationToken cancellationToken)
    {
        await using var output = NewOutput(path);
        await using var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Async = true,
            Encoding = new UTF8Encoding(false),
            Indent = true,
            CloseOutput = false
        });
        await writer.WriteStartDocumentAsync();
        await writer.WriteCommentAsync("Metadata-only Ludarium export. ludarium:// paths never execute or mutate source content.");
        await writer.WriteStartElementAsync(null, "gameList", null);
        long count = 0;
        await foreach (var game in ReadGamesAsync(cancellationToken))
        {
            var claims = await store.ListClaimsAsync("Game", game.Id, cancellationToken);
            var effective = claims.GroupBy(item => item.Field, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => ClaimPolicy.SelectEffective(group)!.Value, StringComparer.OrdinalIgnoreCase);
            await writer.WriteStartElementAsync(null, "game", null);
            await writer.WriteElementStringAsync(null, "path", null, $"ludarium://game/{game.Id}");
            await writer.WriteElementStringAsync(null, "name", null, effective.GetValueOrDefault("officialTitle") ?? game.Title);
            await WriteOptionalElementAsync(writer, "desc", effective.GetValueOrDefault("description"));
            await WriteOptionalElementAsync(writer, "releasedate", NormalizeExportDate(effective.GetValueOrDefault("releaseDate")));
            await WriteOptionalElementAsync(writer, "developer", effective.GetValueOrDefault("developer"));
            await WriteOptionalElementAsync(writer, "publisher", effective.GetValueOrDefault("publisher"));
            await WriteOptionalElementAsync(writer, "genre", effective.GetValueOrDefault("genre"));
            await writer.WriteEndElementAsync();
            count++;
        }
        await writer.WriteEndElementAsync();
        await writer.WriteEndDocumentAsync();
        await writer.FlushAsync();
        return count;
    }

    private async Task<long> WritePegasusAsync(string path, CancellationToken cancellationToken)
    {
        await using var output = NewOutput(path);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false));
        await writer.WriteLineAsync("# Metadata-only Ludarium export; ludarium:// files are identifiers, not executable paths.");
        long count = 0;
        await foreach (var game in ReadGamesAsync(cancellationToken))
        {
            var claims = await store.ListClaimsAsync("Game", game.Id, cancellationToken);
            var effective = claims.GroupBy(item => item.Field, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => ClaimPolicy.SelectEffective(group)!.Value, StringComparer.OrdinalIgnoreCase);
            await writer.WriteLineAsync($"game: {SingleLine(effective.GetValueOrDefault("officialTitle") ?? game.Title)}");
            await writer.WriteLineAsync($"file: ludarium://game/{game.Id}");
            if (effective.GetValueOrDefault("description") is { } description)
                await writer.WriteLineAsync($"description: {SingleLine(description)}");
            if (effective.GetValueOrDefault("developer") is { } developer)
                await writer.WriteLineAsync($"developer: {SingleLine(developer)}");
            if (effective.GetValueOrDefault("publisher") is { } publisher)
                await writer.WriteLineAsync($"publisher: {SingleLine(publisher)}");
            if (effective.GetValueOrDefault("genre") is { } genre)
                await writer.WriteLineAsync($"genre: {SingleLine(genre)}");
            await writer.WriteLineAsync();
            count++;
        }
        return count;
    }

    private async IAsyncEnumerable<Game> ReadGamesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        for (var pageNumber = 1; ; pageNumber++)
        {
            var page = await store.SearchGamesAsync(null, null, pageNumber, pageSize, cancellationToken);
            foreach (var game in page.Items) yield return game;
            if (page.Items.Count == 0 || (long)pageNumber * pageSize >= page.Total) yield break;
        }
    }

    private string ContainedPath(string fileName)
    {
        var path = Path.GetFullPath(Path.Combine(exportRoot, fileName));
        if (!path.StartsWith(exportRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Export path escapes the app-owned export directory.", nameof(fileName));
        return path;
    }
    private static FileStream NewOutput(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    private static async Task WriteOptionalElementAsync(XmlWriter writer, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) await writer.WriteElementStringAsync(null, name, null, value);
    }
    private static string? NormalizeExportDate(string? value) => DateTimeOffset.TryParse(value, out var date)
        ? date.ToString("yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture) : null;
    private static string SingleLine(string value) => value.Replace("\r", " ", StringComparison.Ordinal)
        .Replace("\n", " ", StringComparison.Ordinal).Trim();
}
