using System.Buffers.Binary;
using System.Text;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.UnitTests;

/// <summary>
/// Installable-title and archive formats the content policy already treats as games.
/// </summary>
/// <remarks>
/// Each fixture is synthesized from the documented container header, never from a real title. A
/// format whose extension is shared with unrelated files (.wad, .pkg) is only identified from its
/// signature; without it the file stays Unknown and goes to review.
/// </remarks>
public sealed class PackageFormatIdentificationTests
{
    [Theory]
    [InlineData("roms/ps4/Example/game.pkg", "ps4", "ps4")]
    [InlineData("roms/ps5/Example/game.pkg", "ps5", "ps5")]
    [InlineData("unsorted/game.pkg", null, null)]
    [InlineData("PC/Example/game.pkg", "windows", null)]
    public void PlayStationPackagesAreIdentifiedByTheirCntMagic(string path, string? hint, string? expectedPlatform)
    {
        var header = CntPackage();
        Assert.Equal(new byte[] { 0x7F, 0x43, 0x4E, 0x54 }, header[..4]);

        var classification = ArtifactAnalysis.Classify(path, header, hint);

        Assert.Equal(MediaType.DiscImage, classification.MediaType);
        Assert.Equal(Confidence.Deterministic, classification.Confidence);
        // The magic is shared by PS4 and PS5; only a matching library directory names the console.
        Assert.Equal(expectedPlatform, classification.Platform);
        Assert.Contains(classification.Evidence, item => item.Kind == "signature" && item.Value == "PlayStation CNT package");
    }

    [Theory]
    [InlineData("\u007FPKG")]      // PlayStation 3 package: no fixture proves it, so it is not claimed.
    [InlineData("xar!")]           // macOS installer package.
    [InlineData("\u007FCN")]       // Truncated magic.
    public void APkgWithoutTheCntMagicRemainsUnknown(string magic)
    {
        var header = new byte[0x100];
        Encoding.Latin1.GetBytes(magic).CopyTo(header, 0);

        var classification = ArtifactAnalysis.Classify("roms/ps4/Example/game.pkg", header, "ps4");

        Assert.Equal(MediaType.Unknown, classification.MediaType);
        Assert.DoesNotContain(classification.Evidence, item => item.Kind == "signature");
    }

    [Theory]
    [InlineData("Is")]
    [InlineData("ib")]
    public void WiiInstallableTitlesAreIdentifiedByTheirWadHeader(string type)
    {
        var classification = ArtifactAnalysis.Classify("unsorted/Channel.wad", WiiWad(type));

        Assert.Equal(MediaType.Rom, classification.MediaType);
        Assert.Equal("wii", classification.Platform);
        Assert.Equal(Confidence.Deterministic, classification.Confidence);
        Assert.Contains(classification.Evidence, item => item.Kind == "signature" && item.Value == "Wii WAD");
    }

    [Fact]
    public void ADoomWadIsNotMistakenForAWiiTitle()
    {
        var header = new byte[0x40];
        Encoding.ASCII.GetBytes("IWAD").CopyTo(header, 0);

        var classification = ArtifactAnalysis.Classify("PC/Doom/doom.wad", header);

        Assert.Equal(MediaType.Unknown, classification.MediaType);
        Assert.Null(classification.Platform);
    }

    [Fact]
    public void WiiUArchivesClassifyFromTheirFormatSpecificExtension()
    {
        var classification = ArtifactAnalysis.Classify("roms/wiiu/Example.wua", ReadOnlySpan<byte>.Empty);

        Assert.Equal(MediaType.Archive, classification.MediaType);
        Assert.Equal("wiiu", classification.Platform);
        Assert.Equal(Confidence.Medium, classification.Confidence);
        Assert.Contains(classification.Evidence, item => item.Kind == "extension" && item.Value == ".wua");
    }

    [Theory]
    [InlineData("wad")]
    [InlineData("pkg")]
    [InlineData("wua")]
    public void DerivedTitlesStripTheNewlyIdentifiedExtensions(string extension) =>
        Assert.Contains(extension, ArtifactAnalysis.KnownExtensions);

    private static byte[] CntPackage()
    {
        var header = new byte[0x1000];
        BinaryPrimitives.WriteUInt32BigEndian(header, 0x7F434E54);
        return header;
    }

    private static byte[] WiiWad(string type)
    {
        var header = new byte[0x40];
        BinaryPrimitives.WriteUInt32BigEndian(header, 0x20);              // header size
        Encoding.ASCII.GetBytes(type).CopyTo(header, 4);                    // "Is" or boot2 "ib", then two zero bytes
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x08), 0xA00);  // certificate chain size
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x10), 0x2A4);  // ticket size
        return header;
    }
}
