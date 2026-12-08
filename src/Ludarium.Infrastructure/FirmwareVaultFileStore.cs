using System.Security.Cryptography;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed record FirmwareReconciliationResult(int RemovedUploads, int RemovedOrphans, long ReclaimedBytes);

public sealed class FirmwareVaultFileStore
{
    private readonly string root;

    public FirmwareVaultFileStore(string root)
    {
        this.root = Path.GetFullPath(root);
        Directory.CreateDirectory(this.root);
    }

    public async Task<FirmwareAsset> SaveAsync(FirmwareRequirement requirement, Guid id, string fileName,
        Stream input, long? declaredLength, CancellationToken ct)
    {
        fileName = FirmwarePolicy.ValidateFileName(requirement, fileName);
        if (declaredLength is > 0 && declaredLength > requirement.MaximumBytes)
            throw new FirmwareValidationException($"{requirement.Label} exceeds its upload limit.");
        var directory = ContainedPath($"{requirement.Platform}/{requirement.Slot}");
        Directory.CreateDirectory(directory);
        var location = $"{requirement.Platform}/{requirement.Slot}/{id:N}.bin";
        var destination = ContainedPath(location);
        var temporary = ContainedPath($"{requirement.Platform}/{requirement.Slot}/{id:N}.{Guid.NewGuid():N}.uploading");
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
                    if (length > requirement.MaximumBytes)
                        throw new FirmwareValidationException($"{requirement.Label} exceeds its upload limit.");
                    var copy = Math.Min(header.Length - headerLength, read);
                    if (copy > 0) { buffer.AsSpan(0, copy).CopyTo(header.AsSpan(headerLength)); headerLength += copy; }
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await output.FlushAsync(ct);
            }
            if (length == 0) throw new FirmwareValidationException("Firmware and key files cannot be empty.");
            RejectHostExecutableOrArchive(header.AsSpan(0, headerLength));
            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            File.Move(temporary, destination, false);
            var now = DateTimeOffset.UtcNow;
            return new(id, requirement.Platform, requirement.Slot, requirement.Kind, fileName, length,
                sha256, location, true, now, now);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<FirmwareContent?> OpenAsync(FirmwareAsset asset, CancellationToken ct)
    {
        var path = ContainedPath(asset.Location);
        if (!File.Exists(path)) return null;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length != asset.Length)
                throw new FirmwareIntegrityException("The app-owned firmware length no longer matches its evidence.");
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            if (!actual.Equals(asset.Sha256, StringComparison.Ordinal))
                throw new FirmwareIntegrityException("The app-owned firmware checksum no longer matches its evidence.");
            stream.Position = 0;
            return new(stream, stream.Length, asset.Sha256);
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    public bool Delete(FirmwareAsset asset)
    {
        var path = ContainedPath(asset.Location);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public FirmwareReconciliationResult Reconcile(IReadOnlySet<string> knownLocations)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = new HashSet<string>(knownLocations.Select(NormalizeRelative), comparer);
        var uploads = 0;
        var orphans = 0;
        long bytes = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(root, "*", options).ToArray())
        {
            var relative = NormalizeRelative(Path.GetRelativePath(root, path));
            var upload = relative.EndsWith(".uploading", StringComparison.OrdinalIgnoreCase);
            var orphan = relative.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && !known.Contains(relative);
            if (!upload && !orphan) continue;
            bytes += new FileInfo(path).Length;
            File.Delete(path);
            if (upload) uploads++; else orphans++;
        }
        return new(uploads, orphans, bytes);
    }

    private string ContainedPath(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new FirmwareValidationException("Firmware locations must be app-relative.");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new FirmwareValidationException("The firmware location escapes the app-owned vault.");
        return path;
    }

    private static string NormalizeRelative(string value) => value.Replace('\\', '/').TrimStart('/');

    private static void RejectHostExecutableOrArchive(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("MZ"u8) || header.StartsWith("#!"u8) || header.StartsWith("PK\x03\x04"u8) ||
            (header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 })))
            throw new FirmwareValidationException("Host executables, scripts and archives are not accepted as firmware.");
    }
}
