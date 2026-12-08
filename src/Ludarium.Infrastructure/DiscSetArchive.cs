using System.IO.Compression;
using System.IO.Pipelines;
using System.Text;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>One descriptor and the exact read-only files it names, in the order they are packed.</summary>
public sealed record DiscSet(string EntryPath, IReadOnlyList<string> MemberPaths, long TotalBytes)
{
    public int DiscCount => MemberPaths.Count(BrowserPlayPolicy.IsCueSheet);
}

/// <summary>
/// Serves a descriptor-based disc dump to the browser player as a single streamed ZIP.
/// </summary>
/// <remarks>
/// CUE/BIN is the dominant PlayStation dump layout and M3U is how a multi-disc game names its discs.
/// Both were shapes browser play could not open: a session streams exactly one file, and a descriptor
/// on its own is a text file. Resolving the descriptor and building the archive as it is read keeps
/// every existing invariant — the source library is only ever read, nothing is written beside it, and
/// a set that cannot be fully resolved fails closed instead of playing half a game.
/// </remarks>
public static class DiscSetArchive
{
    /// <summary>A descriptor is a small text file; anything larger is not one.</summary>
    public const long MaximumDescriptorBytes = 256 * 1024;

    /// <summary>Redump multi-track discs stay well below this; a larger set is not a single disc.</summary>
    public const int MaximumTrackFiles = 32;

    /// <summary>No retail game ships more discs than this, and each one costs a resolve.</summary>
    public const int MaximumDiscs = 12;

    private static readonly HashSet<string> TrackExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bin", ".img", ".iso", ".raw", ".wav", ".mp3", ".ogg", ".flac", ".ape"
    };

    /// <summary>Per-disc entries a playlist may name. A playlist of playlists is refused.</summary>
    private static readonly HashSet<string> DiscExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cue", ".chd", ".iso", ".img", ".pbp", ".bin"
    };

    public static bool IsCueSheet(string? relativePath) => BrowserPlayPolicy.IsCueSheet(relativePath);

    public static bool IsPlaylist(string? relativePath) => relativePath is not null &&
        Path.GetExtension(relativePath).Equals(".m3u", StringComparison.OrdinalIgnoreCase);

    public static bool IsDescriptor(string? relativePath) => IsCueSheet(relativePath) || IsPlaylist(relativePath);

    /// <summary>
    /// Read the track file names out of a CUE sheet.
    /// </summary>
    /// <remarks>
    /// A CUE sheet is operator content from a read-only library, so it is parsed defensively: only
    /// FILE lines are honoured, and a name that is anything other than a plain file beside the sheet
    /// is rejected rather than resolved.
    /// </remarks>
    public static IReadOnlyList<string> ParseTrackFiles(string cueText)
    {
        var files = new List<string>();
        foreach (var raw in cueText.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (!line.StartsWith("FILE", StringComparison.OrdinalIgnoreCase) ||
                (line.Length > 4 && !char.IsWhiteSpace(line[4]))) continue;
            var name = ExtractFileName(line[4..]);
            if (name is null) throw new InvalidDataException("A FILE entry in the CUE sheet has no readable name.");
            if (!IsSafeMemberName(name, TrackExtensions))
                throw new InvalidDataException($"The CUE sheet references an unsupported track file '{name}'.");
            if (!files.Contains(name, StringComparer.OrdinalIgnoreCase)) files.Add(name);
            if (files.Count > MaximumTrackFiles)
                throw new InvalidDataException("The CUE sheet references more track files than one disc can hold.");
        }
        if (files.Count == 0) throw new InvalidDataException("The CUE sheet references no track files.");
        return files;
    }

    /// <summary>
    /// Read the disc entries out of an M3U playlist. Comments and blank lines are skipped; every
    /// remaining line must name one plain disc file beside the playlist.
    /// </summary>
    public static IReadOnlyList<string> ParsePlaylist(string playlistText)
    {
        var discs = new List<string>();
        foreach (var raw in playlistText.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (!IsSafeMemberName(line, DiscExtensions))
                throw new InvalidDataException($"The playlist references an unsupported disc entry '{line}'.");
            if (!discs.Contains(line, StringComparer.OrdinalIgnoreCase)) discs.Add(line);
            if (discs.Count > MaximumDiscs)
                throw new InvalidDataException("The playlist references more discs than one game may hold.");
        }
        if (discs.Count == 0) throw new InvalidDataException("The playlist references no discs.");
        return discs;
    }

    /// <summary>
    /// Resolve a descriptor to its complete set, or return null when the set is incomplete, oversized
    /// or unreadable. A partially resolvable game must never start.
    /// </summary>
    public static async Task<DiscSet?> ResolveAsync(IReadOnlyLibraryFileSystem files, LibraryRoot library,
        string descriptorPath, long descriptorSize, long maximumBytes, CancellationToken ct)
    {
        if (!IsDescriptor(descriptorPath) || descriptorSize is <= 0 or > MaximumDescriptorBytes) return null;
        try
        {
            var directory = DirectoryOf(descriptorPath);
            var members = new List<string> { descriptorPath };
            var total = descriptorSize;

            if (IsCueSheet(descriptorPath))
            {
                if (await AddCueTracksAsync(files, library, descriptorPath, members, total, maximumBytes, ct)
                    is not { } cueTotal) return null;
                return new(descriptorPath, members, cueTotal);
            }

            foreach (var disc in ParsePlaylist(await ReadTextAsync(files, library, descriptorPath, ct)))
            {
                var discPath = Combine(directory, disc);
                var size = SizeOf(files, library, discPath);
                if (size <= 0) return null;
                members.Add(discPath);
                total += size;
                if (total > maximumBytes) return null;
                // A playlist entry that is itself a CUE brings its own tracks along.
                if (!IsCueSheet(discPath) || size > MaximumDescriptorBytes) continue;
                if (await AddCueTracksAsync(files, library, discPath, members, total, maximumBytes, ct)
                    is not { } discTotal) return null;
                total = discTotal;
            }
            return new(descriptorPath, members, total);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or
            UnauthorizedAccessException or InvalidOperationException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stream the resolved set as a ZIP the browser core can mount. Entries are stored uncompressed:
    /// disc tracks do not compress usefully and the player only pays for the copy.
    /// </summary>
    public static BrowserPlayContent Open(DiscSet set, IReadOnlyLibraryFileSystem files, LibraryRoot library,
        CancellationToken ct)
    {
        var pipe = new Pipe();
        _ = WriteAsync(pipe.Writer, set, files, library, ct);
        var name = Path.ChangeExtension(BrowserPlayPolicy.SafeFileName(set.EntryPath), ".zip");
        // The archive is produced as it is read, so its exact encoded length is not known up front.
        return new(pipe.Reader.AsStream(), name, 0, null);
    }

    /// <summary>Add a CUE sheet's tracks to the set, or return null when the disc is not complete.</summary>
    private static async Task<long?> AddCueTracksAsync(IReadOnlyLibraryFileSystem files, LibraryRoot library,
        string cuePath, List<string> members, long total, long maximumBytes, CancellationToken ct)
    {
        var directory = DirectoryOf(cuePath);
        foreach (var name in ParseTrackFiles(await ReadTextAsync(files, library, cuePath, ct)))
        {
            var trackPath = Combine(directory, name);
            if (members.Contains(trackPath, StringComparer.OrdinalIgnoreCase)) continue;
            var size = SizeOf(files, library, trackPath);
            if (size <= 0) return null;
            members.Add(trackPath);
            total += size;
            if (total > maximumBytes) return null;
        }
        return total;
    }

    private static async Task WriteAsync(PipeWriter writer, DiscSet set, IReadOnlyLibraryFileSystem files,
        LibraryRoot library, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            await using var output = writer.AsStream(leaveOpen: true);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var member in set.MemberPaths)
            {
                var entry = archive.CreateEntry(BrowserPlayPolicy.SafeFileName(member), CompressionLevel.NoCompression);
                await using var destination = entry.Open();
                await using var source = await files.OpenReadAsync(library, member, ct);
                await source.CopyToAsync(destination, 1024 * 1024, ct);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        // Completing with the failure surfaces a truncated game to the reader as an error rather than
        // as a silently short archive.
        await writer.CompleteAsync(failure);
    }

    private static async Task<string> ReadTextAsync(IReadOnlyLibraryFileSystem files, LibraryRoot library,
        string relativePath, CancellationToken ct)
    {
        await using var content = await files.OpenReadAsync(library, relativePath, ct);
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    private static long SizeOf(IReadOnlyLibraryFileSystem files, LibraryRoot library, string relativePath)
    {
        var info = new FileInfo(files.ResolveContainedPath(library, relativePath));
        return info.Exists ? info.Length : 0;
    }

    private static string Combine(string directory, string name) =>
        directory.Length == 0 ? name : $"{directory}/{name}";

    private static string DirectoryOf(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var index = normalized.LastIndexOf('/');
        return index < 0 ? string.Empty : normalized[..index];
    }

    private static string? ExtractFileName(string remainder)
    {
        var trimmed = remainder.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed[0] == '"')
        {
            var closing = trimmed.IndexOf('"', 1);
            return closing > 1 ? trimmed[1..closing] : null;
        }
        // An unquoted name ends at the track mode keyword that always follows it.
        var end = trimmed.LastIndexOf(' ');
        var name = end > 0 ? trimmed[..end].Trim() : trimmed;
        return name.Length == 0 ? null : name;
    }

    /// <summary>A member must be one plain file beside its descriptor, with an expected extension.</summary>
    private static bool IsSafeMemberName(string name, HashSet<string> extensions) =>
        name.Length is > 0 and <= 200 &&
        name.IndexOfAny(['/', '\\', ':', '\0']) < 0 &&
        !name.Any(char.IsControl) &&
        name is not "." and not ".." &&
        extensions.Contains(Path.GetExtension(name));
}
