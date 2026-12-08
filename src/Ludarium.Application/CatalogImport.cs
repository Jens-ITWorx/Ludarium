using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Ludarium.Domain;

namespace Ludarium.Application;

public sealed class LogiqxCatalogImporter(ICatalogStore store) : ICatalogImporter
{
    private const int BatchSize = 500;

    public async Task<CatalogSource> ImportLogiqxAsync(string name, string version, Stream input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Catalog name is required.", nameof(name));
        if (!input.CanRead) throw new ArgumentException("Catalog stream must be readable.", nameof(input));
        var sourceId = DeterministicGuid($"logiqx|{name.Trim()}|{version.Trim()}");
        var source = new CatalogSource(sourceId, name.Trim(), "LogiqxXml", version.Trim(), null, "Importing", DateTimeOffset.UtcNow, 0);
        await store.UpsertCatalogSourceAsync(source, cancellationToken);

        using var sha256 = SHA256.Create();
        await using var hashingStream = new CryptoStream(input, sha256, CryptoStreamMode.Read, leaveOpen: true);
        using var reader = XmlReader.Create(hashingStream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 512L * 1024 * 1024,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        var batch = new List<CatalogEntry>(BatchSize);
        string? gameName = null;
        var count = 0;
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && (reader.Name.Equals("game", StringComparison.OrdinalIgnoreCase) || reader.Name.Equals("machine", StringComparison.OrdinalIgnoreCase)))
                gameName = reader.GetAttribute("name");
            else if (reader.NodeType == XmlNodeType.EndElement && (reader.Name.Equals("game", StringComparison.OrdinalIgnoreCase) || reader.Name.Equals("machine", StringComparison.OrdinalIgnoreCase)))
                gameName = null;
            else if (reader.NodeType == XmlNodeType.Element && reader.Name.Equals("rom", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(gameName))
            {
                var romName = reader.GetAttribute("name") ?? "unnamed";
                var size = long.TryParse(reader.GetAttribute("size"), out var parsedSize) ? (long?)parsedSize : null;
                var sha = NormalizeHash(reader.GetAttribute("sha256"), 64);
                var sha1 = NormalizeHash(reader.GetAttribute("sha1"), 40);
                var crc = NormalizeHash(reader.GetAttribute("crc"), 8);
                if (sha is null && sha1 is null && crc is null) continue;
                var identity = $"{gameName}\n{romName}\n{size}\n{sha}\n{sha1}\n{crc}";
                batch.Add(new(DeterministicGuid($"{sourceId:N}|{identity}"), sourceId, gameName, romName, size, sha, sha1, crc, identity));
                count++;
                if (batch.Count >= BatchSize) { await store.UpsertCatalogEntriesAsync(batch, cancellationToken); batch.Clear(); }
            }
        }
        if (batch.Count > 0) await store.UpsertCatalogEntriesAsync(batch, cancellationToken);
        var digest = Convert.ToHexString(sha256.Hash ?? throw new InvalidDataException("Catalog checksum was not finalized.")).ToLowerInvariant();
        source = source with { Sha256 = digest, State = "Ready", EntryCount = count, ImportedAt = DateTimeOffset.UtcNow };
        await store.UpsertCatalogSourceAsync(source, cancellationToken);
        await store.MatchCatalogAsync(source.Id, cancellationToken);
        return source;
    }

    private static string? NormalizeHash(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToLowerInvariant();
        return normalized.Length == length && normalized.All(Uri.IsHexDigit) ? normalized : null;
    }

    private static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
}
