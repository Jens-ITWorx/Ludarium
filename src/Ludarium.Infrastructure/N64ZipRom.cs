using System.IO.Compression;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

public static class N64ZipRom
{
    private const int MaximumEntries = 1024;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".n64", ".z64", ".v64" };

    public static async Task<bool> ValidateAsync(Stream source, CancellationToken ct)
    {
        try
        {
            using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            var entry = SelectEntry(archive);
            if (entry is null) return false;
            await using var content = entry.Open();
            var header = new byte[4];
            var offset = 0;
            while (offset < header.Length)
            {
                var read = await content.ReadAsync(header.AsMemory(offset), ct);
                if (read == 0) return false;
                offset += read;
            }
            return header is [0x80, 0x37, 0x12, 0x40] or [0x37, 0x80, 0x40, 0x12] or
                [0x40, 0x12, 0x37, 0x80];
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    public static async Task<BrowserPlayContent> OpenAsync(Stream source, CancellationToken ct)
    {
        ZipArchive? archive = null;
        try
        {
            archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            var entry = SelectEntry(archive) ?? throw new InvalidDataException(
                "The N64 ZIP must contain exactly one bounded ROM entry.");
            await using (var probe = entry.Open())
            {
                var header = new byte[4];
                await probe.ReadExactlyAsync(header, ct);
                if (header is not ([0x80, 0x37, 0x12, 0x40] or [0x37, 0x80, 0x40, 0x12] or
                    [0x40, 0x12, 0x37, 0x80]))
                    throw new InvalidDataException("The N64 ROM header is invalid.");
            }
            var content = new OwnedZipEntryStream(entry.Open(), archive, source, entry.Length);
            archive = null;
            return new(content, BrowserPlayPolicy.SafeFileName(entry.FullName), entry.Length, null);
        }
        catch
        {
            archive?.Dispose();
            await source.DisposeAsync();
            throw;
        }
    }

    private static ZipArchiveEntry? SelectEntry(ZipArchive archive)
    {
        if (archive.Entries.Count is 0 or > MaximumEntries) return null;
        var candidates = archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name) &&
            Extensions.Contains(Path.GetExtension(entry.Name)) && entry.Length is > 0 and <= BrowserPlayPolicy.MaximumRomBytes)
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private sealed class OwnedZipEntryStream(Stream content, ZipArchive archive, Stream source, long length) : Stream
    {
        public override bool CanRead => content.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => content.Flush();
        public override int Read(byte[] buffer, int offset, int count) => content.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            content.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { content.Dispose(); archive.Dispose(); source.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
