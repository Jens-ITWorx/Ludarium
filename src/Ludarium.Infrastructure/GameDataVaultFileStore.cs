using System.Security.Cryptography;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed record StoredGameDataRevision(Stream Content, long Length);
public sealed record GameDataReconciliationResult(int RemovedUploads, int RemovedOrphans, long ReclaimedBytes);

public sealed class GameDataVaultFileStore
{
    public const long MaximumBytes = 64L * 1024 * 1024;
    private readonly string root;

    public GameDataVaultFileStore(string root)
    {
        this.root = Path.GetFullPath(root);
        Directory.CreateDirectory(this.root);
    }

    public async Task<GameDataRevision> SaveAsync(Guid gameId, Guid entryId, Guid revisionId,
        string fileName, Stream input, long? declaredLength, string actor, CancellationToken ct,
        string sourceType = "ManualUpload", string? sourceId = null)
    {
        fileName = GameDataVaultPolicy.ValidateFileName(fileName);
        if (declaredLength is > MaximumBytes)
            throw new GameDataVaultValidationException("Game data exceeds the 64 MiB upload limit.");
        var directory = ContainedPath($"{gameId:N}/{entryId:N}");
        Directory.CreateDirectory(directory);
        var relative = $"{gameId:N}/{entryId:N}/{revisionId:N}.bin";
        var destination = ContainedPath(relative);
        var temporary = ContainedPath($"{gameId:N}/{entryId:N}/{revisionId:N}.{Guid.NewGuid():N}.uploading");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var header = new byte[16];
            var headerLength = 0;
            long length = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    length += read;
                    if (length > MaximumBytes)
                        throw new GameDataVaultValidationException("Game data exceeds the 64 MiB upload limit.");
                    var headerBytes = Math.Min(header.Length - headerLength, read);
                    if (headerBytes > 0)
                    {
                        buffer.AsSpan(0, headerBytes).CopyTo(header.AsSpan(headerLength));
                        headerLength += headerBytes;
                    }
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await output.FlushAsync(ct);
            }
            if (length == 0) throw new GameDataVaultValidationException("Game data is empty.");
            RejectExecutableContent(header.AsSpan(0, headerLength));
            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (File.Exists(destination))
            {
                var existing = await HashExistingAsync(destination, ct);
                if (existing.Length != length || !existing.Sha256.Equals(sha256, StringComparison.Ordinal))
                    throw new ResourceConflictException("The revision id is already used by different content.");
            }
            else
            {
                try
                {
                    File.Move(temporary, destination, false);
                }
                catch (IOException) when (File.Exists(destination))
                {
                    var existing = await HashExistingAsync(destination, ct);
                    if (existing.Length != length || !existing.Sha256.Equals(sha256, StringComparison.Ordinal))
                        throw new ResourceConflictException("The revision id is already used by different content.");
                }
            }
            return new(revisionId, entryId, 0, fileName, "application/octet-stream", length, sha256,
                relative, sourceType, sourceId ?? actor, DateTimeOffset.UtcNow);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<StoredGameDataRevision?> OpenAsync(GameDataRevision revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = ContainedPath(revision.Location);
        if (!File.Exists(path)) return null;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != revision.Length)
                throw new GameDataIntegrityException("The stored game-data length no longer matches its revision evidence.");
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            if (!hash.Equals(revision.Sha256, StringComparison.Ordinal))
                throw new GameDataIntegrityException("The stored game-data checksum no longer matches its revision evidence.");
            stream.Position = 0;
            return new(stream, stream.Length);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public bool Delete(GameDataRevision revision)
    {
        var path = ContainedPath(revision.Location);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        RemoveEmptyParents(Path.GetDirectoryName(path));
        return true;
    }

    public int Delete(IEnumerable<GameDataRevision> revisions)
    {
        var count = 0;
        foreach (var revision in revisions)
            if (Delete(revision)) count++;
        return count;
    }

    public GameDataReconciliationResult Reconcile(IReadOnlySet<string> knownLocations)
    {
        var normalizedKnown = new HashSet<string>(knownLocations.Select(NormalizeRelative),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var uploads = 0;
        var orphans = 0;
        long bytes = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };
        foreach (var path in Directory.EnumerateFiles(root, "*", options).ToArray())
        {
            var relative = NormalizeRelative(Path.GetRelativePath(root, path));
            var upload = relative.EndsWith(".uploading", StringComparison.OrdinalIgnoreCase);
            var orphan = relative.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
                !normalizedKnown.Contains(relative);
            if (!upload && !orphan) continue;
            var length = new FileInfo(path).Length;
            File.Delete(path);
            RemoveEmptyParents(Path.GetDirectoryName(path));
            bytes += length;
            if (upload) uploads++; else orphans++;
        }
        return new(uploads, orphans, bytes);
    }

    private void RemoveEmptyParents(string? directory)
    {
        while (directory is not null && !directory.Equals(root, StringComparison.OrdinalIgnoreCase) &&
               Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private string ContainedPath(string relative)
    {
        if (Path.IsPathRooted(relative))
            throw new GameDataVaultValidationException("Game-data location must be app-relative.");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new GameDataVaultValidationException("Game-data location escapes the app-owned vault.");
        return path;
    }

    private static string NormalizeRelative(string value) => value.Replace('\\', '/').TrimStart('/');

    private static void RejectExecutableContent(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("MZ"u8) || header.StartsWith("#!"u8) ||
            (header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x7F, 0x45, 0x4C, 0x46 })) ||
            IsMachO(header))
            throw new GameDataVaultValidationException("Executable and script content is not accepted by the game-data vault.");
    }

    private static bool IsMachO(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;
        var magic = header[..4];
        return magic.SequenceEqual(new byte[] { 0xFE, 0xED, 0xFA, 0xCE }) ||
               magic.SequenceEqual(new byte[] { 0xFE, 0xED, 0xFA, 0xCF }) ||
               magic.SequenceEqual(new byte[] { 0xCE, 0xFA, 0xED, 0xFE }) ||
               magic.SequenceEqual(new byte[] { 0xCF, 0xFA, 0xED, 0xFE }) ||
               magic.SequenceEqual(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE });
    }

    private static async Task<(long Length, string Sha256)> HashExistingAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = await SHA256.HashDataAsync(stream, ct);
                return (stream.Length, Convert.ToHexString(hash).ToLowerInvariant());
            }
            catch (IOException) when (attempt < 4)
            {
                // Windows can retain the atomic move's exclusive handle for a few milliseconds.
                // Retry only the immutable destination read; uploads and source libraries are untouched.
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (attempt + 1)), ct);
            }
        }
    }
}

public sealed class GameDataVaultValidationException(string message) : Exception(message);
public sealed class GameDataIntegrityException(string message) : Exception(message);
