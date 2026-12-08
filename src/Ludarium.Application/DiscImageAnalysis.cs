using System.Buffers.Binary;
using System.Text;
using Ludarium.Domain;

namespace Ludarium.Application;

public sealed record DiscImageInspection(string? Platform, Confidence Confidence,
    IReadOnlyList<Evidence> Evidence);

public static class DiscImageAnalysis
{
    private const int SectorSize = 2048;
    private const long PrimaryVolumeDescriptorOffset = 16L * SectorSize;
    private const int MaximumDirectoryBytes = 64 * 1024;
    private const int MaximumSystemConfigBytes = 4 * 1024;

    public static async Task<DiscImageInspection> InspectPbpAsync(Stream stream, CancellationToken ct)
    {
        const int headerLength = 40;
        if (!stream.CanSeek || stream.Length < headerLength) return Empty();
        var header = await ReadAtAsync(stream, 0, headerLength, ct);
        if (header.Length != headerLength || !header.AsSpan(0, 4).SequenceEqual("\0PBP"u8)) return Empty();

        var offsets = new uint[8];
        for (var index = 0; index < offsets.Length; index++)
            offsets[index] = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8 + index * 4, 4));
        if (offsets[0] < headerLength || offsets[^1] > stream.Length) return Empty();
        for (var index = 1; index < offsets.Length; index++)
            if (offsets[index] < offsets[index - 1]) return Empty();

        var now = DateTimeOffset.UtcNow;
        var evidence = new List<Evidence>
        {
            new("disc.signature", "PBP", "builtin-pbp", "1", Confidence.Deterministic, now)
        };
        var dataPspLength = offsets[7] - offsets[6];
        var dataPsp = dataPspLength >= 4 ? await ReadAtAsync(stream, offsets[6], 4, ct) : [];
        var dataPsarLength = stream.Length - offsets[7];
        var dataPsar = dataPsarLength >= 8
            ? await ReadAtAsync(stream, offsets[7], (int)Math.Min(16, dataPsarLength), ct)
            : [];
        if (dataPsar.AsSpan().StartsWith("PSISOIMG"u8))
        {
            evidence.Add(new("disc.platform", "psx:PBP:PSISOIMG", "builtin-pbp", "1", Confidence.Deterministic, now));
            return new("psx", Confidence.Deterministic, evidence);
        }
        if (dataPsp.AsSpan().SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }) && dataPsarLength == 0)
        {
            evidence.Add(new("disc.platform", "psp:PBP:ELF", "builtin-pbp", "1", Confidence.Deterministic, now));
            return new("psp", Confidence.Deterministic, evidence);
        }
        return new(null, Confidence.Deterministic, evidence);
    }

    public static async Task<DiscImageInspection> InspectIsoAsync(Stream stream, CancellationToken ct)
    {
        if (!stream.CanSeek || stream.Length < PrimaryVolumeDescriptorOffset + SectorSize)
            return Empty();
        var descriptor = await ReadAtAsync(stream, PrimaryVolumeDescriptorOffset, SectorSize, ct);
        if (descriptor.Length != SectorSize || descriptor[0] != 1 ||
            !descriptor.AsSpan(1, 5).SequenceEqual("CD001"u8) || descriptor[6] != 1)
            return Empty();

        var now = DateTimeOffset.UtcNow;
        var evidence = new List<Evidence>
        {
            new("disc.signature", "ISO9660-CD001", "builtin-iso9660", "1", Confidence.Deterministic, now)
        };
        if (!TryDirectoryRecord(descriptor, 156, out var rootExtent, out var rootLength))
            return new(null, Confidence.Deterministic, evidence);
        var directoryLength = (int)Math.Min(rootLength, MaximumDirectoryBytes);
        var directory = await ReadAtAsync(stream, (long)rootExtent * SectorSize, directoryLength, ct);
        if (directory.Length == 0) return new(null, Confidence.Deterministic, evidence);

        uint systemExtent = 0;
        uint systemLength = 0;
        var hasPspGame = false;
        var hasUmdData = false;
        for (var offset = 0; offset < directory.Length;)
        {
            var length = directory[offset];
            if (length == 0) { offset = ((offset / SectorSize) + 1) * SectorSize; continue; }
            if (offset + length > directory.Length || length < 34) break;
            var nameLength = directory[offset + 32];
            if (33 + nameLength <= length)
            {
                var name = Encoding.ASCII.GetString(directory, offset + 33, nameLength);
                if (name.Equals("SYSTEM.CNF;1", StringComparison.OrdinalIgnoreCase))
                {
                    systemExtent = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(offset + 2, 4));
                    systemLength = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(offset + 10, 4));
                }
                else if (name.Equals("PSP_GAME", StringComparison.OrdinalIgnoreCase)) hasPspGame = true;
                else if (name.Equals("UMD_DATA.BIN;1", StringComparison.OrdinalIgnoreCase)) hasUmdData = true;
            }
            offset += length;
        }
        if (hasPspGame && hasUmdData)
        {
            evidence.Add(new("disc.platform", "psp:PSP_GAME+UMD_DATA.BIN", "builtin-iso9660", "1", Confidence.Deterministic, now));
            return new("psp", Confidence.Deterministic, evidence);
        }
        if (systemExtent == 0 || systemLength == 0) return new(null, Confidence.Deterministic, evidence);
        var config = await ReadAtAsync(stream, (long)systemExtent * SectorSize,
            (int)Math.Min(systemLength, MaximumSystemConfigBytes), ct);
        var text = Encoding.ASCII.GetString(config);
        if (text.Contains("BOOT2", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("cdrom0:", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Add(new("disc.platform", "ps2:SYSTEM.CNF:BOOT2", "builtin-iso9660", "1", Confidence.Deterministic, now));
            return new("ps2", Confidence.Deterministic, evidence);
        }
        if (text.Contains("BOOT", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("cdrom:", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Add(new("disc.platform", "psx:SYSTEM.CNF:BOOT", "builtin-iso9660", "1", Confidence.Deterministic, now));
            return new("psx", Confidence.Deterministic, evidence);
        }
        return new(null, Confidence.Deterministic, evidence);
    }

    private static bool TryDirectoryRecord(byte[] bytes, int offset, out uint extent, out uint length)
    {
        extent = 0; length = 0;
        if (offset < 0 || offset + 34 > bytes.Length || bytes[offset] < 34) return false;
        extent = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 2, 4));
        length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 10, 4));
        return extent > 0 && length > 0;
    }

    private static async Task<byte[]> ReadAtAsync(Stream stream, long offset, int length, CancellationToken ct)
    {
        if (offset < 0 || length <= 0 || offset > stream.Length || stream.Length - offset < length) return [];
        stream.Position = offset;
        var bytes = new byte[length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
        }
        return total == bytes.Length ? bytes : bytes[..total];
    }

    private static DiscImageInspection Empty() => new(null, Confidence.None, []);
}
