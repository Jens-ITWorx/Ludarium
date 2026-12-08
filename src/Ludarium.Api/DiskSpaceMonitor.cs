using Ludarium.Application;

namespace Ludarium.Api;

/// <summary>Reads free space on the mounts Ludarium writes to. Each read is one cheap statfs per mount.</summary>
public sealed class DiskSpaceMonitor(IConfiguration configuration)
{
    public DiskSpaceStatus Status() => DiskSpacePolicy.Evaluate(Locations(), Probe);

    private IEnumerable<(string Name, string Path)> Locations()
    {
        // A location that is not mounted on this host, such as a development machine, is left out.
        (string Name, string? Path)[] candidates =
        [
            ("Database", configuration["PGDATA"]),
            ("App data", "/app/data"),
            ("Cache", "/app/cache"),
            ("Exports", configuration["LUDARIUM_EXPORTS"]),
            ("Backups", configuration["LUDARIUM_BACKUP_PATH"])
        ];
        return candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate.Path) && Directory.Exists(candidate.Path))
            .Select(candidate => (candidate.Name, candidate.Path!));
    }

    private static (long Free, long Total)? Probe(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
