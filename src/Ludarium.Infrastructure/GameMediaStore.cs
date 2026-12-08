using System.Security.Cryptography;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed record StoredGameMedia(Stream Content, string ContentType, long Length);

public sealed class GameMediaStore
{
    public const long MaximumBytes = 32L * 1024 * 1024;
    private readonly string root;

    public GameMediaStore(string root)
    {
        this.root = Path.GetFullPath(root);
        Directory.CreateDirectory(this.root);
    }

    public async Task<GameMedia> SaveAsync(Guid gameId, Guid mediaId, GameMediaKind kind, string title,
        Stream input, long? declaredLength, CancellationToken cancellationToken)
    {
        if (declaredLength is > MaximumBytes)
            throw new MediaValidationException("Media exceeds the 32 MiB upload limit.");
        if (kind is not (GameMediaKind.Screenshot or GameMediaKind.Manual or GameMediaKind.Background or GameMediaKind.Logo))
            throw new MediaValidationException("Local uploads are limited to screenshots, manuals, backgrounds and logos.");

        var directory = ContainedPath(gameId.ToString("N"));
        Directory.CreateDirectory(directory);
        var temporary = ContainedPath($"{gameId:N}/{mediaId:N}.uploading");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var header = new byte[12];
            var headerLength = 0;
            long length = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    length += read;
                    if (length > MaximumBytes)
                        throw new MediaValidationException("Media exceeds the 32 MiB upload limit.");
                    var take = Math.Min(header.Length - headerLength, read);
                    if (take > 0)
                    {
                        buffer.AsSpan(0, take).CopyTo(header.AsSpan(headerLength));
                        headerLength += take;
                    }
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }
            if (length == 0) throw new MediaValidationException("Media is empty.");
            var (contentType, extension) = Detect(header.AsSpan(0, headerLength));
            ValidateKind(kind, contentType);
            var relative = $"{gameId:N}/{mediaId:N}{extension}";
            var destination = ContainedPath(relative);
            File.Move(temporary, destination, false);
            var now = DateTimeOffset.UtcNow;
            return new(mediaId, gameId, kind, LibraryExperiencePolicy.CleanTitle(title, "Media title"),
                "Upload", "Manual", null, relative.Replace('\\', '/'), contentType, length,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), true, false, now);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public Task<StoredGameMedia?> OpenAsync(GameMedia media, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!media.AppOwned || string.IsNullOrWhiteSpace(media.Location) || string.IsNullOrWhiteSpace(media.ContentType))
            return Task.FromResult<StoredGameMedia?>(null);
        var path = ContainedPath(media.Location);
        if (!File.Exists(path)) return Task.FromResult<StoredGameMedia?>(null);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<StoredGameMedia?>(new(stream, media.ContentType, stream.Length));
    }

    public bool Delete(GameMedia media)
    {
        if (!media.AppOwned || string.IsNullOrWhiteSpace(media.Location)) return false;
        var path = ContainedPath(media.Location);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
        return true;
    }

    private string ContainedPath(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new MediaValidationException("Media location must be app-relative.");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new MediaValidationException("Media location escapes the app-owned media directory.");
        return path;
    }

    private static (string ContentType, string Extension) Detect(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 8 && header[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return ("image/png", ".png");
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return ("image/jpeg", ".jpg");
        if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return ("image/webp", ".webp");
        if (header.Length >= 5 && header[..5].SequenceEqual("%PDF-"u8))
            return ("application/pdf", ".pdf");
        throw new MediaValidationException("Use a valid JPEG, PNG, WebP or PDF file.");
    }

    private static void ValidateKind(GameMediaKind kind, string contentType)
    {
        if (kind == GameMediaKind.Manual && contentType != "application/pdf")
            throw new MediaValidationException("Manual uploads must be PDF files.");
        if (kind != GameMediaKind.Manual && !contentType.StartsWith("image/", StringComparison.Ordinal))
            throw new MediaValidationException("This media role requires a JPEG, PNG or WebP image.");
    }
}

public sealed class MediaValidationException(string message) : Exception(message);
