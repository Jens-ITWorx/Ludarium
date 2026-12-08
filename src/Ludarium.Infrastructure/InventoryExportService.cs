using System.Text;
using System.Text.Json;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed class InventoryExportService(ILudariumStore store, string exportRoot) : IInventoryExportService
{
    private const string SchemaVersion = "1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<InventoryExportResult> CreateAsync(string format, CancellationToken cancellationToken)
    {
        var normalized = format.ToLowerInvariant() switch { "json" => "json", "csv" => "csv", "sha256" => "sha256", _ => throw new ArgumentException("Format must be json, csv or sha256.", nameof(format)) };
        Directory.CreateDirectory(exportRoot);
        var createdAt = DateTimeOffset.UtcNow;
        var stamp = createdAt.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        var fileName = normalized switch { "csv" => $"artifacts-{stamp}.csv", "sha256" => $"SHA256SUMS-{stamp}", _ => $"inventory-{stamp}.json" };
        var target = Path.Combine(Path.GetFullPath(exportRoot), fileName);
        try
        {
            var count = normalized switch
            {
                "json" => await WriteJsonAsync(target, createdAt, cancellationToken),
                "csv" => await WriteCsvAsync(target, cancellationToken),
                _ => await WriteSha256Async(target, cancellationToken)
            };
            return new(fileName, normalized, count, createdAt);
        }
        catch
        {
            if (File.Exists(target)) File.Delete(target);
            throw;
        }
    }

    private async Task<long> WriteJsonAsync(string target, DateTimeOffset createdAt, CancellationToken ct)
    {
        await using var output = NewOutput(target);
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("schemaVersion", SchemaVersion);
        writer.WriteString("applicationVersion", ReleaseIdentity.Version);
        writer.WriteString("createdAt", createdAt);
        writer.WriteStartArray("artifacts");
        long count = 0;
        await foreach (var artifact in ReadPagesAsync(ct))
        {
            JsonSerializer.Serialize(writer, artifact, JsonOptions);
            count++;
            if (count % 200 == 0) await writer.FlushAsync(ct);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        await writer.FlushAsync(ct);
        return count;
    }

    private async Task<long> WriteCsvAsync(string target, CancellationToken ct)
    {
        await using var output = NewOutput(target);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: false);
        await writer.WriteLineAsync($"# ludarium-schema-version={SchemaVersion}".AsMemory(), ct);
        await writer.WriteLineAsync($"# ludarium-application-version={ReleaseIdentity.Version}".AsMemory(), ct);
        await writer.WriteLineAsync("id,libraryId,path,size,state,type".AsMemory(), ct);
        long count = 0;
        await foreach (var artifact in ReadPagesAsync(ct))
        {
            await writer.WriteLineAsync($"{artifact.Id},{artifact.LibraryId},{Csv(artifact.RelativePath)},{artifact.Size},{artifact.State},{artifact.MediaType}".AsMemory(), ct);
            count++;
        }
        return count;
    }

    private async Task<long> WriteSha256Async(string target, CancellationToken ct)
    {
        await using var output = NewOutput(target);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: false);
        await writer.WriteLineAsync($"# ludarium-schema-version={SchemaVersion}".AsMemory(), ct);
        await writer.WriteLineAsync($"# ludarium-application-version={ReleaseIdentity.Version}".AsMemory(), ct);
        long count = 0;
        await foreach (var artifact in ReadPagesAsync(ct))
        {
            if (artifact.Sha256 is null) continue;
            await writer.WriteLineAsync($"{artifact.Sha256}  {EscapePath(artifact.RelativePath)}".AsMemory(), ct);
            count++;
        }
        return count;
    }

    private async IAsyncEnumerable<Artifact> ReadPagesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 200;
        for (var pageNumber = 1; ; pageNumber++)
        {
            ct.ThrowIfCancellationRequested();
            var page = await store.SearchArtifactsAsync(null, pageNumber, pageSize, ct);
            foreach (var artifact in page.Items) yield return artifact;
            if ((long)pageNumber * pageSize >= page.Total || page.Items.Count == 0) yield break;
        }
    }

    private static FileStream NewOutput(string target) => new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
    private static string Csv(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    private static string EscapePath(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
