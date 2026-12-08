using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ludarium.Application;

/// <summary>
/// The files of one multi-volume RAR set in a single directory, laid out by name.
/// </summary>
/// <param name="Stem">The shared file name without its volume extension or <c>.partN</c> suffix.</param>
/// <param name="FirstVolume">The first volume (<c>.rar</c> or <c>.part1.rar</c>), or null when it is absent.</param>
/// <param name="Continuations">The continuation volumes in volume order.</param>
/// <param name="Sidecars">The <c>.sfv</c> checksum manifests and <c>.nfo</c> notes that belong to the set.</param>
/// <param name="MissingVolumes">File names of continuation volumes absent from a gap in the numbering.</param>
/// <param name="FirstVolumeName">The file name the first volume has, or would have, in the set's naming.</param>
public sealed record RarSetLayout(string Stem, string? FirstVolume,
    IReadOnlyList<RarContinuation> Continuations, IReadOnlyList<string> Sidecars,
    IReadOnlyList<string> MissingVolumes, string FirstVolumeName);

/// <summary>
/// One continuation volume and its position after the first volume: <c>.r00</c> = 0, <c>.s00</c> = 100,
/// or, in the RAR 5 naming, <c>.part2.rar</c> = 0.
/// </summary>
public sealed record RarContinuation(string FileName, int Index);

/// <summary>
/// Recognises multi-volume RAR sets in both namings: the scene style, <c>name.rar</c> followed by
/// <c>name.r00</c> to <c>name.r99</c>, then <c>name.s00</c> onwards up to <c>name.z99</c>, and the
/// RAR 5 style, <c>name.part1.rar</c>, <c>name.part2.rar</c> and so on. Either is usually accompanied
/// by an <c>.sfv</c> checksum manifest and an <c>.nfo</c> note.
/// </summary>
/// <remarks>
/// Only file names and the header bytes the classifier already reads are used. No volume is ever
/// opened beyond its first bytes, extracted or modified. Nintendo 64 ROMs use <c>.v64</c> and
/// <c>.z64</c>, so a <c>.u00</c>–<c>.z99</c> name only counts as a volume in a set that also has its
/// first volume or an earlier continuation.
/// </remarks>
public static partial class ArchiveSetAnalysis
{
    public const string Rar4Signature = "RAR4";
    public const string Rar5Signature = "RAR5";
    public const string SingleVolume = "single";
    public const string FirstVolume = "first";
    public const string ContinuationVolume = "continuation";
    public const string UnknownVolume = "unknown";

    /// <summary>52 61 72 21 1A 07 00: the marker block of RAR 1.5 to 4.x.</summary>
    public static ReadOnlySpan<byte> Rar4Marker => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];

    /// <summary>52 61 72 21 1A 07 01 00: the RAR 5 signature.</summary>
    public static ReadOnlySpan<byte> Rar5Marker => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    public static bool IsRarSignature(string? signature) => signature is Rar4Signature or Rar5Signature;

    /// <summary>
    /// Read whether a RAR file is a single archive, the first volume of a set or a continuation,
    /// from the main archive header that follows the marker.
    /// </summary>
    /// <remarks>
    /// RAR 4 sets the volume flag (0x0001) on every volume and the first-volume flag (0x0100) on the
    /// first; archivers older than RAR 3 never set the latter, so a flagged volume named <c>.rar</c> is
    /// read as the first by the scene naming convention. RAR 5 omits the volume number field
    /// (archive flag 0x0002) only on the first volume.
    /// </remarks>
    public static string ReadRarVolumeRole(ReadOnlySpan<byte> header, string relativePath)
    {
        if (header.StartsWith(Rar5Marker))
        {
            var offset = Rar5Marker.Length + 4; // header CRC32
            if (!TryReadVInt(header, ref offset, out _) || !TryReadVInt(header, ref offset, out var type) || type != 1 ||
                !TryReadVInt(header, ref offset, out var headerFlags))
                return UnknownVolume;
            if ((headerFlags & 0x0001) != 0 && !TryReadVInt(header, ref offset, out _)) return UnknownVolume;
            if ((headerFlags & 0x0002) != 0 && !TryReadVInt(header, ref offset, out _)) return UnknownVolume;
            if (!TryReadVInt(header, ref offset, out var archiveFlags)) return UnknownVolume;
            return (archiveFlags & 0x0001) == 0 ? SingleVolume : (archiveFlags & 0x0002) == 0 ? FirstVolume : ContinuationVolume;
        }
        if (header.StartsWith(Rar4Marker))
        {
            var marker = Rar4Marker.Length;
            if (header.Length < marker + 5 || header[marker + 2] != 0x73) return UnknownVolume;
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(marker + 3, 2));
            if ((flags & 0x0001) == 0) return SingleVolume;
            if ((flags & 0x0100) != 0) return FirstVolume;
            return Path.GetExtension(relativePath).Equals(".rar", StringComparison.OrdinalIgnoreCase) && PartVolume(relativePath) is null or { Number: 1 }
                ? FirstVolume : ContinuationVolume;
        }
        return UnknownVolume;
    }

    /// <summary>
    /// The position of a scene-style continuation volume after the first (<c>.r00</c> = 0,
    /// <c>.s00</c> = 100, <c>.z99</c> = 899), or null.
    /// </summary>
    public static int? ContinuationIndex(string fileName)
    {
        var match = ContinuationExtension().Match(Path.GetExtension(fileName));
        if (!match.Success) return null;
        var series = char.ToLowerInvariant(match.Groups[1].Value[0]) - 'r';
        return series * 100 + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>The continuation volume file name for <paramref name="index"/> (0 = <c>.r00</c>).</summary>
    public static string ContinuationName(string stem, int index) =>
        $"{stem}.{(char)('r' + index / 100)}{index % 100:D2}";

    /// <summary>
    /// Group the file names of one directory into RAR sets. A set needs a continuation volume, or a
    /// first volume with a checksum manifest or note beside it; a lone <c>.rar</c> is a plain archive.
    /// </summary>
    public static IReadOnlyList<RarSetLayout> FindRarSets(IEnumerable<string> fileNames)
    {
        var names = fileNames.Select(name => Path.GetFileName(name)).Where(name => name.Length > 0).ToArray();
        var stems = new Dictionary<string, (string? First, List<RarContinuation> Continuations)>(StringComparer.OrdinalIgnoreCase);
        var parts = new Dictionary<string, List<(string Name, int Number, int Width)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (PartVolume(name) is { } part)
            {
                if (!parts.TryGetValue(part.Stem, out var volumes)) parts[part.Stem] = volumes = [];
                volumes.Add((name, part.Number, part.Width));
                continue;
            }
            var stem = Path.GetFileNameWithoutExtension(name);
            if (Path.GetExtension(name).Equals(".rar", StringComparison.OrdinalIgnoreCase))
            {
                var entry = stems.GetValueOrDefault(stem, (null, []));
                stems[stem] = (name, entry.Continuations);
            }
            else if (ContinuationIndex(name) is { } index)
            {
                var entry = stems.GetValueOrDefault(stem, (null, []));
                entry.Continuations.Add(new(name, index));
                stems[stem] = entry;
            }
        }
        // Without the first volume or an earlier continuation a .u00–.z99 name is not a volume: the
        // same extensions name Nintendo 64 ROMs.
        foreach (var (stem, (first, continuations)) in stems.ToArray())
            if (first is null && continuations.All(item => item.Index >= ExtendedSeriesStart)) stems.Remove(stem);
        var sidecars = names.Where(name => Path.GetExtension(name).Equals(".sfv", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(name).Equals(".nfo", StringComparison.OrdinalIgnoreCase)).ToArray();
        var candidates = stems.Select(item => new SetCandidate(item.Key, item.Value.First, item.Value.Continuations,
                $"{item.Key}.rar", index => ContinuationName(item.Key, index)))
            .Concat(parts.Select(item =>
            {
                // part1 is the first volume and part2 the first continuation. Absent volumes are named
                // with the digit width the set itself uses.
                var width = item.Value.Max(volume => volume.Width);
                string Name(int number) => $"{item.Key}.part{number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')}.rar";
                return new SetCandidate(item.Key, item.Value.FirstOrDefault(volume => volume.Number == 1).Name,
                    item.Value.Where(volume => volume.Number > 1).Select(volume => new RarContinuation(volume.Name, volume.Number - 2)).ToArray(),
                    Name(1), index => Name(index + 2));
            }))
            .ToArray();
        var result = new List<RarSetLayout>();
        foreach (var candidate in candidates.OrderBy(item => item.Stem, StringComparer.OrdinalIgnoreCase))
        {
            // A release folder normally holds a single set and its notes carry the group's own name;
            // with several sets in one folder only the notes named after a set can be attributed to it.
            var own = candidates.Length == 1
                ? sidecars
                : sidecars.Where(name => Path.GetFileNameWithoutExtension(name).Equals(candidate.Stem, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (candidate.Continuations.Count == 0 && own.Length == 0) continue;
            var ordered = candidate.Continuations.OrderBy(item => item.Index).ToArray();
            var present = ordered.Select(item => item.Index).ToHashSet();
            var missing = ordered.Length == 0 ? [] : Enumerable.Range(0, ordered[^1].Index + 1)
                .Where(index => !present.Contains(index)).Select(candidate.VolumeName).ToArray();
            result.Add(new(candidate.Stem, candidate.First, ordered, own.Order(StringComparer.OrdinalIgnoreCase).ToArray(), missing, candidate.FirstVolumeName));
        }
        return result;
    }

    /// <summary>The stem, number and digit width of a RAR 5 style volume (<c>name.part07.rar</c> = 7), or null.</summary>
    public static (string Stem, int Number, int Width)? PartVolume(string fileName)
    {
        var match = PartVolumeName().Match(Path.GetFileName(fileName));
        return match.Success
            ? (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), match.Groups[2].Value.Length)
            : null;
    }

    /// <summary>Whether <paramref name="fileName"/> is a volume of the set named <paramref name="stem"/>, in either naming.</summary>
    public static bool IsVolumeOf(string fileName, string stem) =>
        PartVolume(fileName) is { } part
            ? part.Stem.Equals(stem, StringComparison.OrdinalIgnoreCase)
            : Path.GetFileNameWithoutExtension(fileName).Equals(stem, StringComparison.OrdinalIgnoreCase) &&
              (Path.GetExtension(fileName).Equals(".rar", StringComparison.OrdinalIgnoreCase) || ContinuationIndex(fileName) is not null);

    /// <summary>The index of <c>.u00</c>, the first continuation whose extension a ROM can also have.</summary>
    private const int ExtendedSeriesStart = 300;

    private sealed record SetCandidate(string Stem, string? First, IReadOnlyList<RarContinuation> Continuations,
        string FirstVolumeName, Func<int, string> VolumeName);

    /// <summary>
    /// The file names an SFV checksum manifest lists. Each entry is a name followed by its CRC-32
    /// as eight hex digits; comment lines start with a semicolon.
    /// </summary>
    public static IReadOnlyList<string> ParseSfvNames(string text) => text.Replace("\r", string.Empty, StringComparison.Ordinal)
        .Split('\n').Select(line => SfvEntry().Match(line.Trim())).Where(match => match.Success)
        .Select(match => match.Groups[1].Value.Trim()).Where(name => name.Length > 0).ToArray();

    private static bool TryReadVInt(ReadOnlySpan<byte> bytes, ref int offset, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && offset < bytes.Length; shift += 7)
        {
            var current = bytes[offset++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0) return true;
        }
        return false;
    }

    [GeneratedRegex(@"^\.([r-z])(\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ContinuationExtension();

    [GeneratedRegex(@"^(.+)\.part(\d{1,4})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex PartVolumeName();

    [GeneratedRegex(@"^(?!;)(.+?)\s+[0-9a-fA-F]{8}$")]
    private static partial Regex SfvEntry();
}
