using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed partial class ReadOnlyLibraryFileSystem : IReadOnlyLibraryFileSystem
{
    public const int OpenReadBufferSize = 16 * 1024;

    public RootVerification Verify(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) return new(false, false, false, "The configured root does not exist.");
            using var enumerator = Directory.EnumerateFileSystemEntries(full).GetEnumerator();
            var hasEntries = enumerator.MoveNext();
            // Unix mount flags are the authoritative deployment check. On Windows a non-destructive probe cannot prove mount mode.
            var readOnly = !OperatingSystem.IsWindows() && IsUnixReadOnly(full);
            return new(true, true, readOnly, readOnly ? "Root is readable and mounted read-only." : "Root is readable; read-only mount could not be confirmed.", hasEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(Directory.Exists(path), false, false, $"Root is not readable: {ex.Message}");
        }
    }

    public async IAsyncEnumerable<FileObservation> EnumerateAsync(LibraryRoot root,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = root.Recursive,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var path in Directory.EnumerateFiles(root.Path, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root.Path, path).Replace('\\', '/');
            if (root.Exclusions?.Any(x => GlobMatch(relative, x)) == true) continue;
            var info = new FileInfo(path);
            yield return new(relative, info.Length, info.LastWriteTimeUtc);
            await Task.Yield();
        }
    }

    public ValueTask<Stream> OpenReadAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ResolveContainedPath(root, relativePath);
        // A small buffer serves the header sniffing and the many short structured reads (ISO, ZIP, CUE).
        // Reads at least this large, such as the 1 MiB pooled hashing chunks and streamed play content,
        // bypass the FileStream buffer entirely, so a larger per-open buffer only cost an allocation.
        Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            OpenReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return ValueTask.FromResult(stream);
    }

    public string ResolveContainedPath(LibraryRoot root, string relativePath)
    {
        if (Path.IsPathFullyQualified(relativePath)) throw new InvalidOperationException("Only relative library paths are allowed.");
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
        var candidate = Path.GetFullPath(Path.Combine(rootPath, relativePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison) && !candidate.Equals(rootPath, comparison))
            throw new InvalidOperationException("Path escapes the configured library root.");
        RejectLinkedPathComponents(rootPath, candidate);
        return candidate;
    }

    private static void RejectLinkedPathComponents(string rootPath, string candidate)
    {
        var relative = Path.GetRelativePath(rootPath, candidate);
        if (relative == ".") return;

        var current = rootPath;
        foreach (var component in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            var entry = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current) : new FileInfo(current);
            if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Linked paths are not allowed inside a library root.");
        }
    }

    private static bool GlobMatch(string value, string pattern)
    {
        var normalizedValue = value.Replace('\\', '/');
        var normalizedPattern = pattern.Trim().Replace('\\', '/').TrimStart('/');
        if (normalizedPattern.Length == 0) return false;
        if (!normalizedPattern.Contains('/') && !normalizedPattern.Contains('*') && !normalizedPattern.Contains('?'))
            return Path.GetFileName(normalizedValue).Equals(normalizedPattern, StringComparison.OrdinalIgnoreCase);
        var expression = System.Text.RegularExpressions.Regex.Escape(normalizedPattern)
            .Replace("\\*\\*", ".*", StringComparison.Ordinal)
            .Replace("\\*", "[^/]*", StringComparison.Ordinal)
            .Replace("\\?", "[^/]", StringComparison.Ordinal);
        return System.Text.RegularExpressions.Regex.IsMatch(normalizedValue, $"^{expression}$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
    }

    private static bool IsUnixReadOnly(string path)
    {
        const string mountInfo = "/proc/self/mountinfo";
        if (!File.Exists(mountInfo)) return false;

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string? bestMount = null;
        var bestReadOnly = false;
        foreach (var line in File.ReadLines(mountInfo))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6) continue;
            var mountPoint = DecodeMountInfoPath(fields[4]);
            if (!fullPath.Equals(mountPoint, StringComparison.Ordinal) &&
                !fullPath.StartsWith(Path.TrimEndingDirectorySeparator(mountPoint) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            if (bestMount is not null && mountPoint.Length <= bestMount.Length) continue;

            bestMount = mountPoint;
            bestReadOnly = fields[5].Split(',').Contains("ro", StringComparer.Ordinal);
        }
        return bestMount is not null && bestReadOnly;
    }

    private static string DecodeMountInfoPath(string value) => value
        .Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);
}
