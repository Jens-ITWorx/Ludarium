using System.Text.RegularExpressions;

namespace Ludarium.Infrastructure;

/// <summary>
/// Deletes export files older than the export retention period. Only names the export services write
/// are considered (inventory, artifact CSV, checksum list, game catalog, gamelist, Pegasus metadata,
/// support bundle); anything else an operator put in the directory is left alone.
/// </summary>
public static partial class ExportRetention
{
    public static bool IsExportName(string fileName) => ExportName().IsMatch(fileName);

    public static int Prune(string? root, DateTimeOffset cutoff)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return 0;
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(root))
        {
            if (!IsExportName(Path.GetFileName(path)) || File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime) continue;
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    [GeneratedRegex(@"^(?:inventory-\d{8}-\d{6}-\d{3}\.json|artifacts-\d{8}-\d{6}-\d{3}\.csv|SHA256SUMS-\d{8}-\d{6}-\d{3}|game-catalog-\d{8}-\d{6}-\d{3}\.json|gamelist-\d{8}-\d{6}-\d{3}\.xml|metadata\.pegasus-\d{8}-\d{6}-\d{3}\.txt|ludarium-support-\d{8}-\d{6}\.zip)$")]
    private static partial Regex ExportName();
}
