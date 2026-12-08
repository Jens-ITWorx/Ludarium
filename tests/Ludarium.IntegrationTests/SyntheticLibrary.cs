using System.Runtime.CompilerServices;
using System.Text;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.IntegrationTests;

/// <summary>
/// An in-memory library of synthetic files. Nothing is written to disk, and the scan can only read.
/// </summary>
internal sealed class SyntheticLibrary : IReadOnlyLibraryFileSystem
{
    private readonly Dictionary<string, byte[]> entries = new(StringComparer.Ordinal);

    public DateTimeOffset ModifiedAt { get; } = DateTimeOffset.UtcNow.AddDays(-3);

    public IReadOnlyCollection<string> Paths => entries.Keys;

    public byte[] this[string path] => entries[path];

    public void Add(string relativePath, byte[] content) => entries[relativePath] = content;

    public void Add(string relativePath, string text) => entries[relativePath] = Encoding.UTF8.GetBytes(text);

    public void Remove(string relativePath) => entries.Remove(relativePath);

    public RootVerification Verify(string path) => new(true, true, true, "Synthetic in-memory library.", HasEntries: entries.Count > 0);

    public async IAsyncEnumerable<FileObservation> EnumerateAsync(LibraryRoot root, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var (path, content) in entries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new(path, content.Length, ModifiedAt);
        }
    }

    public ValueTask<Stream> OpenReadAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken) =>
        entries.TryGetValue(relativePath, out var content)
            ? ValueTask.FromResult<Stream>(new MemoryStream(content, writable: false))
            : ValueTask.FromException<Stream>(new FileNotFoundException("Synthetic file is gone.", relativePath));

    public string ResolveContainedPath(LibraryRoot root, string relativePath) => Path.Combine(root.Path, relativePath);

    /// <summary>A RAR 4 volume header: first volumes carry flags 0x0101, continuations 0x0001.</summary>
    public static byte[] Rar4Volume(bool first, int payload) =>
        [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0x00, 0x00, 0x73, 0x01, first ? (byte)0x01 : (byte)0x00,
            0x0D, 0x00, 0, 0, 0, 0, 0, 0, (byte)payload, (byte)(payload >> 8)];

    /// <summary>
    /// Add a scene-style RAR set: <c>stem.rar</c>, <c>stem.r00</c>.. and, optionally, a checksum
    /// manifest and the group's note.
    /// </summary>
    public IReadOnlyList<string> AddRarSet(string directory, string stem, int continuations, bool sidecars = true, IReadOnlyCollection<int>? skip = null)
    {
        var added = new List<string>();
        var first = $"{directory}/{stem}.rar";
        Add(first, Rar4Volume(true, added.Count));
        added.Add(first);
        var listed = new List<string> { $"{stem}.rar" };
        for (var index = 0; index < continuations; index++)
        {
            var name = ArchiveSetAnalysis.ContinuationName(stem, index);
            listed.Add(name);
            if (skip?.Contains(index) == true) continue;
            Add($"{directory}/{name}", Rar4Volume(false, index + 1));
            added.Add($"{directory}/{name}");
        }
        if (sidecars)
        {
            Add($"{directory}/{stem}.sfv", "; synthetic manifest\n" + string.Join('\n', listed.Select(name => $"{name} 00000000")) + "\n");
            Add($"{directory}/group.nfo", "synthetic release note");
            added.Add($"{directory}/{stem}.sfv");
            added.Add($"{directory}/group.nfo");
        }
        return added;
    }

    /// <summary>
    /// A RAR 5 volume header: marker, header CRC, size, type 1 (main archive), no header flags and the
    /// archive flags: volume (0x0001) and, on every volume after the first, volume number (0x0002).
    /// </summary>
    public static byte[] Rar5Volume(bool first, int number) => first
        ? [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00, 0, 0, 0, 0, 0x03, 0x01, 0x00, 0x01]
        : [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00, 0, 0, 0, 0, 0x04, 0x01, 0x00, 0x03, (byte)(number & 0x7F)];

    /// <summary>A RAR 5 style set: <c>stem.part01.rar</c> to <c>stem.partNN.rar</c>.</summary>
    public void AddRar5PartSet(string directory, string stem, int volumes, IReadOnlyCollection<int>? skip = null)
    {
        for (var number = 1; number <= volumes; number++)
            if (skip?.Contains(number) != true)
                Add($"{directory}/{stem}.part{number:D2}.rar", Rar5Volume(number == 1, number - 1));
    }

    /// <summary>A repacked Windows installer: bootstrapper, numbered and selective payloads and helpers.</summary>
    public void AddRepack(string directory, int payloads)
    {
        Add($"{directory}/setup.exe", "MZ-synthetic-bootstrapper"u8.ToArray());
        for (var index = 1; index <= payloads; index++) Add($"{directory}/fg-{index:D2}.bin", $"payload-{index}");
        Add($"{directory}/fg-selective-english.bin", "selective payload");
        Add($"{directory}/fg-optional-bonus.bin", "optional payload");
        Add($"{directory}/Verify BIN files before installation.bat", "rem synthetic, never executed");
        Add($"{directory}/Visit the repacker.url", "[InternetShortcut]\nURL=http://example.invalid/\n");
        Add($"{directory}/setup.ini", "[synthetic]\n");
        Add($"{directory}/fg-{payloads + 1:D2}.bin.partial", "interrupted download");
    }

    /// <summary>A three-track CUE/BIN disc whose tracks have no platform-revealing location.</summary>
    public void AddCueDisc(string directory, string name)
    {
        var cue = new StringBuilder();
        for (var track = 1; track <= 3; track++)
        {
            cue.Append(CultureInvariant($"FILE \"{name} (Track {track}).bin\" BINARY\n  TRACK {track:D2} MODE2/2352\n    INDEX 01 00:00:00\n"));
            Add($"{directory}/{name} (Track {track}).bin", $"track-{track}-{name}");
        }
        Add($"{directory}/{name}.cue", cue.ToString());
    }

    private static string CultureInvariant(FormattableString value) => FormattableString.Invariant(value);
}
