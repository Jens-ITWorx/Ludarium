using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ludarium.Domain;
using OpenMcdf;

namespace Ludarium.Application;

public static partial class ArtifactAnalysis
{
    private static readonly Dictionary<string, string> PlatformDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pc"] = "windows",
        ["windows"] = "windows",
        ["nes"] = "nes",
        ["snes"] = "snes",
        ["n64"] = "n64",
        ["gb"] = "gb",
        ["gbc"] = "gbc",
        ["gba"] = "gba",
        ["nds"] = "nds",
        ["3ds"] = "3ds",
        ["ngc"] = "gamecube",
        ["gamecube"] = "gamecube",
        ["wii"] = "wii",
        ["switch"] = "switch",
        ["switch 2"] = "switch2",
        ["switch2"] = "switch2",
        ["ps1"] = "psx",
        ["psx"] = "psx",
        ["ps2"] = "ps2",
        ["ps3"] = "ps3",
        ["ps4"] = "ps4",
        ["ps5"] = "ps5",
        ["psp"] = "psp",
        ["psv"] = "psvita",
        ["psvita"] = "psvita",
        ["wiiu"] = "wiiu",
        ["xbox"] = "xbox",
        ["xbox360"] = "xbox360",
        // Sega directories vary widely between collections; every common spelling resolves to the
        // canonical platform so a hardware-named folder is never silently ignored.
        ["genesis"] = "genesis",
        ["megadrive"] = "genesis",
        ["mega-drive"] = "genesis",
        ["sega-genesis"] = "genesis",
        ["segagenesis"] = "genesis",
        ["md"] = "genesis",
        ["sms"] = "mastersystem",
        ["mastersystem"] = "mastersystem",
        ["master-system"] = "mastersystem",
        ["gg"] = "gamegear",
        ["gamegear"] = "gamegear",
        ["game-gear"] = "gamegear",
        ["32x"] = "sega32x",
        ["sega32x"] = "sega32x",
        ["segacd"] = "segacd",
        ["saturn"] = "saturn",
        ["dreamcast"] = "dreamcast"
    };

    /// <summary>
    /// Platform values written by earlier Ludarium versions, mapped to their canonical name so a
    /// catalog scanned before the Sega platforms existed keeps resolving after an upgrade.
    /// </summary>
    private static readonly Dictionary<string, string> PlatformAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sega-genesis"] = "genesis",
        ["megadrive"] = "genesis",
        ["sms"] = "mastersystem",
        ["gg"] = "gamegear"
    };

    /// <summary>Resolve any historical or shorthand platform value to its canonical name.</summary>
    public static string? CanonicalPlatform(string? platform) => platform is null ? null
        : PlatformAliases.TryGetValue(platform, out var canonical) ? canonical : platform;

    private static readonly Dictionary<string, (MediaType Type, string? Platform)> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".nes"] = (MediaType.Rom, "nes"),
        [".sfc"] = (MediaType.Rom, "snes"),
        [".smc"] = (MediaType.Rom, "snes"),
        [".z64"] = (MediaType.Rom, "n64"),
        [".n64"] = (MediaType.Rom, "n64"),
        [".v64"] = (MediaType.Rom, "n64"),
        [".gb"] = (MediaType.Rom, "gb"),
        [".gbc"] = (MediaType.Rom, "gbc"),
        [".gba"] = (MediaType.Rom, "gba"),
        [".nds"] = (MediaType.Rom, "nds"),
        [".cue"] = (MediaType.DiscDescriptor, null),
        [".m3u"] = (MediaType.DiscDescriptor, null),
        [".iso"] = (MediaType.DiscImage, null),
        [".chd"] = (MediaType.DiscImage, null),
        [".cso"] = (MediaType.DiscImage, null),
        [".isz"] = (MediaType.DiscImage, null),
        [".rvz"] = (MediaType.DiscImage, null),
        [".wbfs"] = (MediaType.DiscImage, null),
        // GameCube and Wii container formats the Dolphin player accepts. Without these a linked
        // .gcm/.gcz/.wia disc classified as Unknown and could never become a launch candidate.
        [".gcm"] = (MediaType.DiscImage, null),
        [".gcz"] = (MediaType.DiscImage, null),
        [".wia"] = (MediaType.DiscImage, null),
        [".wud"] = (MediaType.DiscImage, "wiiu"),
        [".wux"] = (MediaType.DiscImage, "wiiu"),
        // Cemu's Wii U archive (ZArchive). The extension is specific to the format; it packs a
        // title's file tree, so it is an archive rather than a disc image.
        [".wua"] = (MediaType.Archive, "wiiu"),
        [".gdi"] = (MediaType.DiscDescriptor, null),
        [".cdi"] = (MediaType.DiscImage, "dreamcast"),
        [".pbp"] = (MediaType.DiscImage, null),
        [".3ds"] = (MediaType.Rom, "3ds"),
        [".cia"] = (MediaType.Rom, "3ds"),
        [".vpk"] = (MediaType.Archive, "psvita"),
        [".md"] = (MediaType.Rom, "genesis"),
        [".gen"] = (MediaType.Rom, "genesis"),
        [".smd"] = (MediaType.Rom, "genesis"),
        [".32x"] = (MediaType.Rom, "sega32x"),
        [".sms"] = (MediaType.Rom, "mastersystem"),
        [".gg"] = (MediaType.Rom, "gamegear"),
        [".sg"] = (MediaType.Rom, "sg1000"),
        [".xci"] = (MediaType.DiscImage, "switch"),
        [".nsp"] = (MediaType.DiscImage, "switch"),
        [".nup"] = (MediaType.DiscImage, "switch2"),
        [".zip"] = (MediaType.Archive, null),
        [".7z"] = (MediaType.Archive, null),
        [".exe"] = (MediaType.WindowsPackage, "windows"),
        [".msi"] = (MediaType.WindowsPackage, "windows"),
        [".msix"] = (MediaType.WindowsPackage, "windows"),
        [".appx"] = (MediaType.WindowsPackage, "windows"),
        [".pdf"] = (MediaType.Document, null),
        [".txt"] = (MediaType.Document, null)
    };

    /// <summary>
    /// Platforms whose dumps are raw disc tracks. A bare BIN or IMG is only a disc track inside one
    /// of these libraries; elsewhere it is far more likely to be an installer payload, so it stays
    /// unclassified rather than being promoted to a disc image on a guess.
    /// </summary>
    private static readonly HashSet<string> DiscTrackPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "psx", "ps2", "segacd", "saturn", "dreamcast", "3do", "pcecd"
    };

    /// <summary>
    /// Extensions shared by unrelated formats. They classify only when their header signature is
    /// present: a .wad may be a Wii title or a Doom data file, and a .pkg may be a PlayStation 4/5,
    /// PlayStation 3 or macOS installer package. Without the signature they remain Unknown. A .rar
    /// is only an archive when the RAR marker is present.
    /// </summary>
    private static readonly string[] SignatureOnlyExtensions = [".wad", ".pkg", ".rar"];

    /// <summary>
    /// Every extension the identifier recognises, without its leading dot.
    /// </summary>
    /// <remarks>
    /// A derived title has to strip the same set, and that list used to be maintained separately in
    /// SQL. It drifted: a Mega Drive ROM became "Sonic md" because the query had never heard of the
    /// extension the identifier reads a Mega Drive header from.
    /// </remarks>
    public static IReadOnlyCollection<string> KnownExtensions { get; } =
        Extensions.Keys.Concat(SignatureOnlyExtensions).Select(key => key.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The platforms that use the 0x7F "CNT" package container.</summary>
    private static readonly HashSet<string> CntPackagePlatforms = new(StringComparer.OrdinalIgnoreCase) { "ps4", "ps5" };

    public static Classification Classify(string relativePath, ReadOnlySpan<byte> header, string? platformHint = null)
    {
        platformHint = CanonicalPlatform(platformHint);
        var ext = Path.GetExtension(relativePath);
        var evidence = new List<Evidence>();
        var now = DateTimeOffset.UtcNow;
        MediaType? signatureType = null;
        string? signature = null;
        if (header.StartsWith("MZ"u8)) { signatureType = MediaType.WindowsPackage; signature = "PE/MZ"; }
        else if (header.StartsWith("PK\x03\x04"u8)) { signatureType = MediaType.Archive; signature = "ZIP"; }
        // RAR marker blocks: 52 61 72 21 1A 07 00 (RAR 1.5-4.x) and 52 61 72 21 1A 07 01 00 (RAR 5).
        // Every volume of a multi-volume set opens with the marker, so the archive header that follows
        // tells a first volume from a continuation without reading past the bytes already in hand.
        else if (header.StartsWith(ArchiveSetAnalysis.Rar5Marker)) { signatureType = MediaType.Archive; signature = ArchiveSetAnalysis.Rar5Signature; }
        else if (header.StartsWith(ArchiveSetAnalysis.Rar4Marker)) { signatureType = MediaType.Archive; signature = ArchiveSetAnalysis.Rar4Signature; }
        else if (header.StartsWith("NES\x1A"u8)) { signatureType = MediaType.Rom; signature = "iNES"; }
        else if (header.StartsWith("MComprHD"u8)) { signatureType = MediaType.DiscImage; signature = "CHD"; }
        else if (header.StartsWith("CISO"u8)) { signatureType = MediaType.DiscImage; signature = "PSP CSO"; }
        else if (header.StartsWith("\0PBP"u8)) { signatureType = MediaType.DiscImage; signature = "PlayStation PBP"; }
        else if (header.StartsWith("PFS0"u8)) { signatureType = MediaType.DiscImage; signature = "Switch PFS0"; }
        // Eglantine's NUP bundle (a base game with its updates and DLC) opens with "NUP" and format 1.
        // Only Eglantine reads it, so a NUP is a Switch 2 game wherever it lies (ADR 0099).
        else if (header.StartsWith("NUP\x01"u8)) { signatureType = MediaType.DiscImage; signature = "Eglantine NUP"; }
        // PlayStation 4/5 packages open with 0x7F 'C' 'N' 'T'. The magic does not tell the two consoles
        // apart, so the platform comes only from a ps4/ps5 library directory.
        else if (header.StartsWith("\u007FCNT"u8)) { signatureType = MediaType.DiscImage; signature = "PlayStation CNT package"; }
        // Wii installable titles: a 0x20-byte header size followed by the "Is" (or boot2 "ib") type.
        else if (header.Length >= 8 && header[..4].SequenceEqual(new byte[] { 0x00, 0x00, 0x00, 0x20 }) &&
            (header.Slice(4, 4).SequenceEqual("Is\0\0"u8) || header.Slice(4, 4).SequenceEqual("ib\0\0"u8)))
        { signatureType = MediaType.Rom; signature = "Wii WAD"; }
        else if (header.Length >= 0x104 && header.Slice(0x100, 4).SequenceEqual("HEAD"u8)) { signatureType = MediaType.DiscImage; signature = "Switch XCI"; }
        else if (header.Length >= 8 && header.Slice(4, 4).SequenceEqual(new byte[] { 0x24, 0xFF, 0xAE, 0x51 })) { signatureType = MediaType.Rom; signature = "GBA"; }
        else if (header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x80, 0x37, 0x12, 0x40 })) { signatureType = MediaType.Rom; signature = "N64 big-endian"; }
        else if (header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x37, 0x80, 0x40, 0x12 })) { signatureType = MediaType.Rom; signature = "N64 byte-swapped"; }
        else if (header.Length >= 4 && header[..4].SequenceEqual(new byte[] { 0x40, 0x12, 0x37, 0x80 })) { signatureType = MediaType.Rom; signature = "N64 little-endian"; }
        // Nintendo optical media carry an exact magic word. Without it a bare .iso can only be told
        // apart by its directory name, which is what left GameCube and Wii games unresolvable.
        else if (header.Length >= 0x20 && BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0x18, 4)) == 0x5D1C9EA3)
        { signatureType = MediaType.DiscImage; signature = "Wii disc"; }
        else if (header.Length >= 0x20 && BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0x1C, 4)) == 0xC2339F3D)
        { signatureType = MediaType.DiscImage; signature = "GameCube disc"; }
        else if (header.Length >= 0x108 && header.Slice(0x100, 4).SequenceEqual("SEGA"u8)) { signatureType = MediaType.Rom; signature = "Sega cartridge"; }
        // Master System and Game Gear share the "TMR SEGA" header. Its offset depends on ROM size,
        // and the region nibble at +0x0F is what separates the two systems.
        else if (TryFindSegaEightBitHeader(header, out var segaEightBit)) { signatureType = MediaType.Rom; signature = segaEightBit; }
        else if (header.Length >= 0x150 && header.Slice(0x104, 4).SequenceEqual(new byte[] { 0xCE, 0xED, 0x66, 0x66 })) { signatureType = MediaType.Rom; signature = "Game Boy cartridge"; }
        else if (header.Length >= 0x160 && header.Slice(0xC0, 4).SequenceEqual(new byte[] { 0x24, 0xFF, 0xAE, 0x51 })) { signatureType = MediaType.Rom; signature = "Nintendo DS cartridge"; }
        else if (TryFindSnesHeader(header, out _)) { signatureType = MediaType.Rom; signature = "SNES cartridge"; }
        if (signature is not null) evidence.Add(new("signature", signature, "builtin", "1", Confidence.Deterministic, now));
        if (signature is not null) AddRomSemanticEvidence(signature, header, evidence, now);
        // MediaType.Rom is the default enum value, so a missing extension must be detected by the
        // lookup result rather than by comparing the media type against default. Conflating the two
        // classified every ROM extension without a matching header signature as Unknown.
        var knownExtension = Extensions.TryGetValue(ext, out var byExtension);
        if (!knownExtension &&
            (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase) || ext.Equals(".img", StringComparison.OrdinalIgnoreCase)) &&
            platformHint is not null && DiscTrackPlatforms.Contains(platformHint))
        {
            byExtension = (MediaType.DiscImage, platformHint);
            knownExtension = true;
        }
        if (knownExtension) evidence.Add(new("extension", ext.ToLowerInvariant(), "builtin", "1", Confidence.Medium, now));
        var extensionConflictsWithDirectory = signatureType is null && platformHint is not null && byExtension.Platform is not null &&
            !platformHint.Equals(byExtension.Platform, StringComparison.OrdinalIgnoreCase);
        if (extensionConflictsWithDirectory)
            evidence.Add(new("platform.conflict", $"directory:{platformHint};extension:{byExtension.Platform}", "builtin", "1", Confidence.High, now));
        var type = signatureType ?? (!knownExtension || extensionConflictsWithDirectory ? MediaType.Unknown : byExtension.Type);
        var signaturePlatform = signature switch
        {
            "iNES" => "nes",
            "GBA" => "gba",
            "N64 big-endian" or "N64 byte-swapped" or "N64 little-endian" => "n64",
            "Sega cartridge" => SegaCartridgePlatform(header),
            "Sega Master System cartridge" => "mastersystem",
            "Sega Game Gear cartridge" => "gamegear",
            "GameCube disc" => "gamecube",
            "Wii disc" => "wii",
            "Game Boy cartridge" => ext.Equals(".gbc", StringComparison.OrdinalIgnoreCase) ? "gbc" : "gb",
            "Nintendo DS cartridge" => "nds",
            "SNES cartridge" => "snes",
            "PSP CSO" => "psp",
            "Switch PFS0" or "Switch XCI" => "switch",
            "Eglantine NUP" => "switch2",
            "Wii WAD" => "wii",
            _ => null
        };
        var platform = signaturePlatform ?? platformHint ?? byExtension.Platform;
        // ADR 0099: Switch 2 games use Switch 1's NSP/XCI containers, so for these two platforms alone the
        // folder decides. A Switch 2 folder claims nothing that is not a Switch container.
        var switch2Container = platformHint == "switch2" &&
            (signaturePlatform == "switch" || (signaturePlatform is null && byExtension.Platform == "switch"));
        if (switch2Container)
        {
            platform = "switch2";
            evidence.Add(new("platform.family", "switch:switch2", "configured-path", "1", Confidence.High, now));
        }
        else if (platformHint == "switch2" && platform == "switch2")
        {
            platform = signaturePlatform ?? byExtension.Platform;
        }
        if (signature == "PlayStation CNT package" && (platform is null || !CntPackagePlatforms.Contains(platform)))
            platform = null;
        if (signature is ArchiveSetAnalysis.Rar4Signature or ArchiveSetAnalysis.Rar5Signature)
        {
            var volume = ArchiveSetAnalysis.ReadRarVolumeRole(header, relativePath);
            evidence.Add(new("archive.volume", volume, "rar-header", "1", Confidence.Deterministic, now));
            // A continuation volume is one slice of the archive its first volume names. It carries no
            // platform of its own, so it never becomes a separate game in the catalog.
            if (volume == ArchiveSetAnalysis.ContinuationVolume) platform = null;
        }
        if (signaturePlatform is not null && platformHint is not null && !switch2Container &&
            !signaturePlatform.Equals(platformHint, StringComparison.OrdinalIgnoreCase))
            evidence.Add(new("platform.conflict", $"directory:{platformHint};signature:{signaturePlatform}",
                "builtin", "1", Confidence.High, now));
        if (platformHint is not null)
            evidence.Add(new("directory.platform", platformHint, "configured-path", "1",
                signaturePlatform is null ? Confidence.High : Confidence.Medium, now));
        var confidence = signatureType is not null ? Confidence.Deterministic
            : extensionConflictsWithDirectory ? Confidence.Low
            : !knownExtension ? Confidence.None : Confidence.Medium;
        return new(type, platform, confidence, evidence, type != MediaType.Unknown, $"classify:{ext.TrimStart('.').ToLowerInvariant()}");
    }

    private static void AddRomSemanticEvidence(string signature, ReadOnlySpan<byte> header, List<Evidence> evidence, DateTimeOffset observedAt)
    {
        void Add(string kind, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) evidence.Add(new($"rom.{kind}", value, "builtin-header", "1", Confidence.Deterministic, observedAt));
        }
        switch (signature)
        {
            case "iNES" when header.Length >= 16:
                Add("mapper", (((header[7] & 0xF0) | (header[6] >> 4))).ToString(CultureInfo.InvariantCulture));
                Add("prgBytes", (header[4] * 16 * 1024).ToString(CultureInfo.InvariantCulture));
                Add("chrBytes", (header[5] * 8 * 1024).ToString(CultureInfo.InvariantCulture));
                Add("mirroring", (header[6] & 0x08) != 0 ? "four-screen" : (header[6] & 1) != 0 ? "vertical" : "horizontal");
                break;
            case "GBA" when header.Length >= 0xBD:
                Add("title", HeaderText(header.Slice(0xA0, 12))); Add("gameCode", HeaderText(header.Slice(0xAC, 4)));
                Add("makerCode", HeaderText(header.Slice(0xB0, 2))); Add("revision", header[0xBC].ToString(CultureInfo.InvariantCulture));
                Add("region", NintendoRegion(header[0xAF]));
                break;
            case "Nintendo DS cartridge" when header.Length >= 0x1F:
                Add("title", HeaderText(header[..12])); Add("gameCode", HeaderText(header.Slice(12, 4)));
                Add("makerCode", HeaderText(header.Slice(16, 2))); Add("unitCode", header[18].ToString(CultureInfo.InvariantCulture));
                Add("revision", header[30].ToString(CultureInfo.InvariantCulture)); Add("region", NintendoRegion(header[15]));
                break;
            case "Game Boy cartridge" when header.Length >= 0x150:
                Add("title", HeaderText(header.Slice(0x134, 15))); Add("makerCode", HeaderText(header.Slice(0x144, 2)));
                Add("cartridgeType", $"0x{header[0x147]:x2}"); Add("revision", header[0x14C].ToString(CultureInfo.InvariantCulture));
                Add("region", header[0x14A] == 0 ? "japan" : "world");
                break;
            case "N64 big-endian" when header.Length >= 0x40:
                Add("title", HeaderText(header.Slice(0x20, 20))); Add("gameCode", HeaderText(header.Slice(0x3B, 4)));
                Add("region", NintendoRegion(header[0x3E]));
                break;
            case "Sega cartridge" when header.Length >= 0x200:
                Add("console", HeaderText(header.Slice(0x100, 16)));
                Add("domesticTitle", HeaderText(header.Slice(0x120, 48))); Add("internationalTitle", HeaderText(header.Slice(0x150, 48)));
                Add("serial", HeaderText(header.Slice(0x180, 14))); Add("region", HeaderText(header.Slice(0x1F0, 3)));
                break;
            case "Sega Master System cartridge" or "Sega Game Gear cartridge"
                when TryFindSegaEightBitHeader(header, out _) && TryFindSegaEightBitOffset(header, out var segaOffset):
                // "TMR SEGA" is followed by a reserved word, a checksum, a five-digit BCD product
                // code whose top digit shares a byte with the version, and the region/size byte.
                Add("checksum", $"{header[segaOffset + 0x0B]:x2}{header[segaOffset + 0x0A]:x2}");
                Add("productCode", $"{header[segaOffset + 0x0E] >> 4:x1}{header[segaOffset + 0x0D]:x2}{header[segaOffset + 0x0C]:x2}");
                Add("revision", (header[segaOffset + 0x0E] & 0x0F).ToString(CultureInfo.InvariantCulture));
                Add("region", SegaEightBitRegion(header[segaOffset + 0x0F] >> 4));
                break;
            case "GameCube disc" or "Wii disc" when header.Length >= 0x500:
                Add("gameCode", HeaderText(header[..4]));
                Add("makerCode", HeaderText(header.Slice(4, 2)));
                Add("discNumber", header[6].ToString(CultureInfo.InvariantCulture));
                Add("revision", header[7].ToString(CultureInfo.InvariantCulture));
                Add("title", HeaderText(header.Slice(0x20, 64)));
                Add("region", NintendoDiscRegion(header[3]));
                break;
            case "SNES cartridge" when TryFindSnesHeader(header, out var offset):
                Add("title", HeaderText(header.Slice(offset, 21))); Add("mapMode", $"0x{header[offset + 0x15]:x2}");
                Add("cartridgeType", $"0x{header[offset + 0x16]:x2}"); Add("region", SnesRegion(header[offset + 0x19]));
                Add("makerCode", $"0x{header[offset + 0x1A]:x2}"); Add("revision", header[offset + 0x1B].ToString(CultureInfo.InvariantCulture));
                break;
        }
    }

    /// <summary>
    /// Separate a Mega Drive/Genesis cartridge from a 32X or Sega CD dump. All three carry "SEGA"
    /// at 0x100; the rest of the console name field names the actual hardware.
    /// </summary>
    private static string SegaCartridgePlatform(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x110) return "genesis";
        var console = HeaderText(header.Slice(0x100, 16)).ToUpperInvariant();
        if (console.Contains("32X", StringComparison.Ordinal)) return "sega32x";
        if (console.Contains("SEGACD", StringComparison.Ordinal) ||
            console.Contains("MEGA CD", StringComparison.Ordinal)) return "segacd";
        return "genesis";
    }

    /// <summary>
    /// Locate the "TMR SEGA" header an 8-bit Sega ROM places near the end of its first bank. The
    /// region nibble in the byte after the header separates Master System from Game Gear.
    /// </summary>
    private static bool TryFindSegaEightBitOffset(ReadOnlySpan<byte> header, out int offset)
    {
        foreach (var candidate in new[] { 0x7FF0, 0x3FF0, 0x1FF0 })
            if (candidate + 0x10 <= header.Length && header.Slice(candidate, 8).SequenceEqual("TMR SEGA"u8))
            { offset = candidate; return true; }
        offset = 0;
        return false;
    }

    private static string SegaEightBitRegion(int region) => region switch
    {
        0x3 => "japan",
        0x4 => "export",
        0x5 => "japan",
        0x6 => "export",
        0x7 => "international",
        _ => "unknown"
    };

    /// <summary>The fourth character of a GameCube or Wii game code is its region.</summary>
    private static string NintendoDiscRegion(byte code) => (char)code switch
    {
        'E' => "usa",
        'J' => "japan",
        'P' => "europe",
        'D' => "germany",
        'F' => "france",
        'I' => "italy",
        'S' => "spain",
        'K' or 'T' => "korea",
        'U' => "australia",
        _ => "unknown"
    };

    private static bool TryFindSegaEightBitHeader(ReadOnlySpan<byte> header, out string signature)
    {
        foreach (var candidate in new[] { 0x7FF0, 0x3FF0, 0x1FF0 })
        {
            if (candidate + 0x10 > header.Length) continue;
            if (!header.Slice(candidate, 8).SequenceEqual("TMR SEGA"u8)) continue;
            var region = header[candidate + 0x0F] >> 4;
            signature = region is 0x5 or 0x6 or 0x7
                ? "Sega Game Gear cartridge"
                : "Sega Master System cartridge";
            return true;
        }
        signature = string.Empty;
        return false;
    }

    private static bool TryFindSnesHeader(ReadOnlySpan<byte> header, out int offset)
    {
        foreach (var candidate in new[] { 0x7FC0, 0x81C0, 0xFFC0, 0x101C0 })
        {
            if (candidate + 0x20 > header.Length) continue;
            var mapMode = header[candidate + 0x15] & 0x3f;
            var complement = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(candidate + 0x1C, 2));
            var checksum = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(candidate + 0x1E, 2));
            if (mapMode is 0x20 or 0x21 or 0x22 or 0x23 or 0x25 or 0x30 or 0x31 or 0x32 or 0x35 &&
                checksum is not 0 and not 0xffff && (checksum ^ complement) == 0xffff)
            { offset = candidate; return true; }
        }
        offset = -1;
        return false;
    }

    private static string HeaderText(ReadOnlySpan<byte> bytes) =>
        new string(Encoding.ASCII.GetString(bytes).Where(character => character is >= ' ' and not '\u007f').ToArray()).Trim(' ', '\xff');
    private static string NintendoRegion(byte code) => char.ToUpperInvariant((char)code) switch
    {
        'J' => "japan",
        'E' => "usa",
        'P' or 'D' or 'F' or 'I' or 'S' or 'H' or 'X' or 'Y' => "europe",
        'K' => "korea",
        'C' => "china",
        'A' => "world",
        _ => "unknown"
    };
    private static string SnesRegion(byte code) => code switch
    {
        0 => "japan",
        1 or 13 or 15 => "usa",
        2 or 3 or 6 or 7 or 8 or 9 or 10 or 11 => "europe",
        4 => "scandinavia",
        5 => "sweden",
        12 => "canada",
        14 => "korea",
        16 => "brazil",
        17 => "australia",
        _ => "unknown"
    };

    public static string? InferPlatformHint(string libraryName, string libraryPath, string relativePath)
    {
        foreach (var candidate in new[] { Path.GetFileName(Path.TrimEndingDirectorySeparator(libraryPath)), libraryName })
            if (candidate is not null && PlatformDirectories.TryGetValue(NormalizePlatformDirectory(candidate), out var rootPlatform))
                return rootPlatform;

        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return null;
        var platformIndex = segments[0].Equals("roms", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return platformIndex < segments.Length && PlatformDirectories.TryGetValue(NormalizePlatformDirectory(segments[platformIndex]), out var platform)
            ? platform : null;
    }

    private static string NormalizePlatformDirectory(string value) => value.Trim().Replace("-Games", string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>The platform a console folder name stands for (<c>ngc</c> → gamecube, <c>switch 2</c> → switch2), or null.</summary>
    public static string? PlatformOfDirectory(string folder) =>
        PlatformDirectories.TryGetValue(NormalizePlatformDirectory(folder), out var platform) ? platform : null;

    public static async Task<HashResult> HashAsync(Stream stream, bool compatibilityHashes, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var crc = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long total = 0;
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                if (compatibilityHashes) { sha1.AppendData(buffer, 0, read); crc.Append(buffer.AsSpan(0, read)); }
                total += read;
            }
            return new(Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
                compatibilityHashes ? Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant() : string.Empty,
                compatibilityHashes ? Convert.ToHexString(crc.GetCurrentHash()).ToLowerInvariant() : string.Empty, total);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public static IReadOnlyList<string> ParseCueReferences(string text) => CueFileRegex().Matches(text)
        .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();

    public static IReadOnlyList<string> ParseM3uReferences(string text) => text.Replace("\r", string.Empty, StringComparison.Ordinal)
        .Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).ToArray();

    public static bool IsSafeRelativeReference(string value) => !string.IsNullOrWhiteSpace(value) && value[0] is not '/' and not '\\' && !Path.IsPathFullyQualified(value) &&
        !value.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(x => x == "..");

    [GeneratedRegex("(?im)^\\s*FILE\\s+(?:\"([^\"]+)\"|(\\S+))")]
    private static partial Regex CueFileRegex();
}

public sealed record PeInspection(string Machine, string Kind, bool IsDll, bool IsManaged,
    bool HasResources, string? Subsystem, IReadOnlyDictionary<string, string> VersionInfo,
    Confidence Confidence, IReadOnlyList<Evidence> Evidence);

public static partial class WindowsPackageAnalysis
{
    public static IReadOnlyDictionary<string, string> InspectMsiSummary(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("MSI path must be absolute.", nameof(path));
        using var root = RootStorage.OpenRead(path);
        using var summary = root.OpenStream("\u0005SummaryInformation");
        if (summary.Length > 1024 * 1024) throw new InvalidDataException("MSI summary information exceeds the configured limit.");
        var bytes = new byte[summary.Length];
        summary.ReadExactly(bytes);
        return ParsePropertySet(bytes);
    }

    private static Dictionary<string, string> ParsePropertySet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 48 || BinaryPrimitives.ReadUInt16LittleEndian(bytes) != 0xfffe)
            throw new InvalidDataException("MSI summary information has an invalid property-set header.");
        var sectionOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(44, 4));
        if (sectionOffset < 0 || sectionOffset + 8 > bytes.Length) throw new InvalidDataException("MSI summary section is out of bounds.");
        var propertyCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(sectionOffset + 4, 4));
        if (propertyCount is < 0 or > 256 || sectionOffset + 8 + propertyCount * 8 > bytes.Length)
            throw new InvalidDataException("MSI summary property table exceeds its bounds.");
        var names = new Dictionary<int, string>
        {
            [2] = "Title",
            [3] = "Subject",
            [4] = "Author",
            [5] = "Keywords",
            [6] = "Comments",
            [7] = "Template",
            [8] = "LastSavedBy",
            [9] = "PackageCode",
            [18] = "CreatingApplication"
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < propertyCount; index++)
        {
            var entry = sectionOffset + 8 + index * 8;
            var propertyId = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(entry, 4));
            if (!names.TryGetValue(propertyId, out var name)) continue;
            var valueOffset = sectionOffset + BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(entry + 4, 4));
            if (valueOffset < 0 || valueOffset + 8 > bytes.Length) continue;
            var type = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(valueOffset, 4));
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(valueOffset + 4, 4));
            if (length is <= 0 or > 65536) continue;
            string? value = type switch
            {
                30 when valueOffset + 8 + length <= bytes.Length => Encoding.Latin1.GetString(bytes.Slice(valueOffset + 8, length)).TrimEnd('\0'),
                31 when valueOffset + 8 + length * 2 <= bytes.Length => Encoding.Unicode.GetString(bytes.Slice(valueOffset + 8, length * 2)).TrimEnd('\0'),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(value)) result[name] = value;
        }
        if (result.TryGetValue("Template", out var template))
        {
            var parts = template.Split(';', 2);
            if (parts[0].Length > 0) result["Architecture"] = parts[0];
            if (parts.Length > 1 && parts[1].Length > 0) result["Language"] = parts[1];
        }
        return result;
    }

    public static PeInspection InspectPe(Stream stream)
    {
        if (!stream.CanSeek) throw new ArgumentException("PE inspection requires a bounded seekable stream.", nameof(stream));
        var original = stream.Position;
        try
        {
            using var reader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!reader.HasMetadata && reader.PEHeaders.PEHeader is null) throw new BadImageFormatException("Not a valid PE image.");
            var coff = reader.PEHeaders.CoffHeader;
            var pe = reader.PEHeaders.PEHeader;
            var machine = coff.Machine switch
            {
                Machine.I386 => "x86",
                Machine.Amd64 => "x64",
                Machine.Arm => "arm",
                Machine.Arm64 => "arm64",
                Machine.IA64 => "ia64",
                _ => $"unknown-0x{(ushort)coff.Machine:x4}"
            };
            var isDll = (coff.Characteristics & Characteristics.Dll) != 0;
            var evidence = new List<Evidence>
            {
                new("pe.machine", machine, "pe-reader", "1", Confidence.Deterministic, DateTimeOffset.UtcNow),
                new("pe.kind", isDll ? "library" : "executable", "pe-reader", "1", Confidence.Deterministic, DateTimeOffset.UtcNow)
            };
            if (pe is not null) evidence.Add(new("pe.subsystem", pe.Subsystem.ToString(), "pe-reader", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
            var versionInfo = ReadVersionInfo(reader);
            foreach (var (key, value) in versionInfo)
                evidence.Add(new($"pe.version.{key}", value, "pe-version-resource", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
            return new(machine, isDll ? "library" : "executable", isDll, reader.HasMetadata,
                pe?.ResourceTableDirectory.Size > 0, pe?.Subsystem.ToString(), versionInfo, Confidence.Deterministic, evidence);
        }
        finally { stream.Position = original; }
    }

    private static Dictionary<string, string> ReadVersionInfo(PEReader reader)
    {
        const int maxResourceBytes = 4 * 1024 * 1024;
        var directory = reader.PEHeaders.PEHeader?.ResourceTableDirectory;
        if (directory is null || directory.Value.RelativeVirtualAddress == 0 || directory.Value.Size < 16) return new Dictionary<string, string>();
        try
        {
            var rootRva = directory.Value.RelativeVirtualAddress;
            var resource = reader.GetSectionData(rootRva).GetContent(0, Math.Min(directory.Value.Size, maxResourceBytes));
            var bytes = resource.AsSpan();
            var typeDirectory = FindDirectoryEntry(bytes, 0, 16);
            if (typeDirectory < 0) return new Dictionary<string, string>();
            var nameDirectory = FirstDirectoryChild(bytes, typeDirectory);
            var dataEntry = nameDirectory < 0 ? -1 : FirstDataChild(bytes, nameDirectory);
            if (dataEntry < 0 || dataEntry + 16 > bytes.Length) return new Dictionary<string, string>();
            var dataRva = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(dataEntry, 4));
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(dataEntry + 4, 4));
            if (size <= 0 || size > maxResourceBytes) return new Dictionary<string, string>();
            var versionBytes = reader.GetSectionData(dataRva).GetContent(0, size).AsSpan();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in new[] { "ProductName", "ProductVersion", "FileVersion", "CompanyName", "FileDescription", "InternalName", "OriginalFilename" })
                if (ReadVersionString(versionBytes, key) is { Length: > 0 } value) result[key] = value;
            return result;
        }
        catch (BadImageFormatException) { return new Dictionary<string, string>(); }
        catch (ArgumentOutOfRangeException) { return new Dictionary<string, string>(); }
    }

    private static int FindDirectoryEntry(ReadOnlySpan<byte> bytes, int directoryOffset, int id)
    {
        if (directoryOffset < 0 || directoryOffset + 16 > bytes.Length) return -1;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(directoryOffset + 12, 2)) +
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(directoryOffset + 14, 2));
        for (var index = 0; index < count; index++)
        {
            var entry = directoryOffset + 16 + index * 8;
            if (entry + 8 > bytes.Length) return -1;
            var name = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(entry, 4));
            if ((name & 0x80000000) == 0 && name == id)
                return (int)(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(entry + 4, 4)) & 0x7fffffff);
        }
        return -1;
    }

    private static int FirstDirectoryChild(ReadOnlySpan<byte> bytes, int directoryOffset) => FirstChild(bytes, directoryOffset, true);
    private static int FirstDataChild(ReadOnlySpan<byte> bytes, int directoryOffset) => FirstChild(bytes, directoryOffset, false);
    private static int FirstChild(ReadOnlySpan<byte> bytes, int directoryOffset, bool directory)
    {
        if (directoryOffset < 0 || directoryOffset + 24 > bytes.Length) return -1;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(directoryOffset + 12, 2)) +
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(directoryOffset + 14, 2));
        for (var index = 0; index < count; index++)
        {
            var entry = directoryOffset + 16 + index * 8;
            if (entry + 8 > bytes.Length) return -1;
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(entry + 4, 4));
            if (((offset & 0x80000000) != 0) == directory) return (int)(offset & 0x7fffffff);
        }
        return -1;
    }

    private static string? ReadVersionString(ReadOnlySpan<byte> bytes, string key)
    {
        var keyBytes = Encoding.Unicode.GetBytes(key + '\0');
        var keyOffset = bytes.IndexOf(keyBytes);
        if (keyOffset < 6) return null;
        var valueCharacters = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(keyOffset - 4, 2));
        var valueOffset = (keyOffset + keyBytes.Length + 3) & ~3;
        var valueBytes = Math.Min(valueCharacters * 2, bytes.Length - valueOffset);
        if (valueOffset < 0 || valueBytes <= 0) return null;
        return Encoding.Unicode.GetString(bytes.Slice(valueOffset, valueBytes)).TrimEnd('\0').Trim();
    }

    public static IReadOnlyList<int> MissingNumberedPayloads(IEnumerable<string> fileNames)
    {
        var numbers = fileNames.Select(Path.GetFileName).Select(x => NumberedPayloadRegex().Match(x ?? string.Empty))
            .Where(x => x.Success).Select(x => int.Parse(x.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Order().ToArray();
        if (numbers.Length < 2) return [];
        return Enumerable.Range(numbers[0], numbers[^1] - numbers[0] + 1).Except(numbers).ToArray();
    }

    /// <summary>
    /// Whether a file is named like a repacker's installer payload: FitGirl's <c>fg-01.bin</c>,
    /// <c>fg-selective-english.bin</c> or <c>fg-optional-bonus.bin</c>, or ElAmigos' <c>elamigos-1.bin</c>.
    /// </summary>
    public static bool IsRepackPayload(string fileName) => RepackPayloadRegex().IsMatch(Path.GetFileName(fileName));

    [GeneratedRegex("(?:^|[-_.])(\\d{1,4})\\.(?:bin|cab|dat)$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberedPayloadRegex();

    [GeneratedRegex("^(?:fg|elamigos)-[a-z0-9-]+\\.bin$", RegexOptions.IgnoreCase)]
    private static partial Regex RepackPayloadRegex();
}
