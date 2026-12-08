using System.IO.Compression;
using System.Text.Json;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

public sealed class SupportBundleService(ILudariumStore store, string exportRoot) : ISupportBundleService
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<SupportBundleResult> CreateAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(exportRoot);
        var createdAt = DateTimeOffset.UtcNow;
        var fileName = $"ludarium-support-{createdAt:yyyyMMdd-HHmmss}.zip";
        var target = Path.Combine(Path.GetFullPath(exportRoot), fileName);
        var libraries = await store.ListLibrariesAsync(cancellationToken);
        var scans = await store.ListScansAsync(cancellationToken);
        var findings = await store.ListFindingsAsync(cancellationToken);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await WriteJsonAsync(archive, "system.json", new { applicationVersion = ReleaseIdentity.Version, schemaVersion = PostgresStore.CurrentSchemaVersion, createdAt, telemetry = false, externalProvidersRequired = false }, cancellationToken);
        await WriteJsonAsync(archive, "libraries.json", libraries.Select(x => new { x.Id, x.Name, x.Kind, x.Enabled, x.IsAvailable, x.IsReadOnly, x.LastVerifiedAt, path = "[redacted]" }), cancellationToken);
        await WriteJsonAsync(archive, "scans.json", scans.Select(x => new { x.Id, x.LibraryId, x.Mode, x.State, x.Stage, x.ItemsCompleted, x.BytesCompleted, x.CreatedAt, x.StartedAt, x.FinishedAt, error = x.Error is null ? null : "[redacted diagnostic; consult local logs]" }), cancellationToken);
        // Finding text can contain source paths or analyzer/provider diagnostics. Export only the
        // operational classification; the local authenticated UI remains the place for details.
        await WriteJsonAsync(archive, "findings.json", findings.Select(x => new { x.Id, x.Category, x.Severity, message = "[redacted finding detail; consult the local authenticated UI]", x.CreatedAt }), cancellationToken);
        await WriteJsonAsync(archive, "capabilities.json", new { peHeaders = true, peVersionResources = true, msiSummaryInformation = true, msiDatabaseProperties = true, msiMediaAndFileRelations = true, msiCabinetExtraction = false, zipCentralDirectory = true, sevenZipInspection = true, logiqx = true, cue = true, m3u = true, gameDataVault = true, sourceMutation = false, executableLaunch = false }, cancellationToken);
        return new(fileName, createdAt, libraries.Count, scans.Count);
    }

    private static async Task WriteJsonAsync<T>(ZipArchive archive, string name, T value, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.SmallestSize);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, Options, cancellationToken);
    }
}
