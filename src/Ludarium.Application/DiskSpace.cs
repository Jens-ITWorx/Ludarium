namespace Ludarium.Application;

/// <summary>Free space on one place Ludarium writes to.</summary>
/// <param name="Name">What is stored there; never the host path.</param>
/// <param name="State"><c>Ok</c>, <c>Low</c>, <c>Critical</c> or <c>Unknown</c>.</param>
public sealed record DiskVolumeStatus(string Name, string State, long? FreeBytes, long? TotalBytes);

/// <summary>The worst state across all volumes, and each volume.</summary>
public sealed record DiskSpaceStatus(string State, IReadOnlyList<DiskVolumeStatus> Volumes);

/// <summary>
/// Decides how worrying free space is. The limits are absolute: PostgreSQL stops at zero free bytes
/// however large the disk is, and a percentage would warn far too early on a large array.
/// </summary>
public static class DiskSpacePolicy
{
    public const string Ok = "Ok";
    public const string Low = "Low";
    public const string Critical = "Critical";
    public const string Unknown = "Unknown";

    public const long LowBytes = 20L * 1024 * 1024 * 1024;

    /// <summary>Below this PostgreSQL can run out during one scan's write-ahead log.</summary>
    public const long CriticalBytes = 5L * 1024 * 1024 * 1024;

    public static DiskSpaceStatus Evaluate(IEnumerable<(string Name, string Path)> locations,
        Func<string, (long Free, long Total)?> probe)
    {
        var volumes = locations.Select(location =>
        {
            var space = probe(location.Path);
            return new DiskVolumeStatus(location.Name, space is { } known ? StateOf(known.Free) : Unknown, space?.Free, space?.Total);
        }).ToArray();
        var state = volumes.Any(volume => volume.State == Critical) ? Critical
            : volumes.Any(volume => volume.State == Low) ? Low
            : volumes.Any(volume => volume.State == Ok) ? Ok : Unknown;
        return new(state, volumes);
    }

    private static string StateOf(long freeBytes) =>
        freeBytes < CriticalBytes ? Critical : freeBytes < LowBytes ? Low : Ok;
}
