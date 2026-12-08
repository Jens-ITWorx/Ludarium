using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.UnitTests;

/// <summary>
/// Scene-style multi-volume RAR sets, recognised from names and the header bytes the classifier
/// already reads. Every header here is synthesized in memory; no archive is ever opened or extracted.
/// </summary>
public sealed class ArchiveSetAnalysisTests
{
    /// <summary>A RAR 4 marker followed by a main archive header (type 0x73) with the given flags.</summary>
    internal static byte[] Rar4Header(ushort flags) =>
        [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0x00, 0x00, 0x73, (byte)flags, (byte)(flags >> 8), 0x0D, 0x00, 0, 0, 0, 0, 0, 0];

    /// <summary>A RAR 5 signature followed by a main archive header with the given archive flags.</summary>
    internal static byte[] Rar5Header(byte archiveFlags) =>
        [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00, 0xAA, 0xBB, 0xCC, 0xDD, 0x03, 0x01, 0x00, archiveFlags, 0, 0];

    [Theory]
    [InlineData((ushort)0x0000, "game.rar", "single")]
    [InlineData((ushort)0x0101, "game.rar", "first")]
    [InlineData((ushort)0x0001, "game.rar", "first")]
    [InlineData((ushort)0x0001, "game.r00", "continuation")]
    [InlineData((ushort)0x0001, "game.s12", "continuation")]
    public void Rar4HeadersAreArchivesWithTheirVolumeRole(ushort flags, string path, string role)
    {
        var result = ArtifactAnalysis.Classify($"PS5/Game.PS5-DUPLEX/{path}", Rar4Header(flags), "ps5");

        Assert.Equal(MediaType.Archive, result.MediaType);
        Assert.Equal(Confidence.Deterministic, result.Confidence);
        Assert.Contains(result.Evidence, item => item.Kind == "signature" && item.Value == "RAR4");
        Assert.Contains(result.Evidence, item => item.Kind == "archive.volume" && item.Value == role && item.Source == "rar-header");
        // A continuation is a slice of the archive its first volume names, never a game of its own.
        Assert.Equal(role == "continuation" ? null : "ps5", result.Platform);
    }

    [Theory]
    [InlineData((byte)0x00, "single")]
    [InlineData((byte)0x01, "first")]
    [InlineData((byte)0x03, "continuation")]
    public void Rar5HeadersAreArchivesWithTheirVolumeRole(byte archiveFlags, string role)
    {
        var result = ArtifactAnalysis.Classify("roms/psp/Game.rar", Rar5Header(archiveFlags), "psp");

        Assert.Equal(MediaType.Archive, result.MediaType);
        Assert.Contains(result.Evidence, item => item.Kind == "signature" && item.Value == "RAR5");
        Assert.Contains(result.Evidence, item => item.Kind == "archive.volume" && item.Value == role);
    }

    [Fact]
    public void ARarNameWithoutTheMarkerStaysUnknown()
    {
        var result = ArtifactAnalysis.Classify("PC/Game/game.rar", "not-a-rar-archive"u8, "windows");
        Assert.Equal(MediaType.Unknown, result.MediaType);
        Assert.Equal("unknown", ArchiveSetAnalysis.ReadRarVolumeRole("Rar!\u001a\u0007\u0000"u8, "x.rar"));
    }

    [Theory]
    [InlineData("game.r00", 0)]
    [InlineData("game.R07", 7)]
    [InlineData("game.r99", 99)]
    [InlineData("game.s00", 100)]
    [InlineData("game.t05", 205)]
    [InlineData("game.u00", 300)]
    [InlineData("game.v87", 487)]
    [InlineData("game.w12", 512)]
    [InlineData("game.z99", 899)]
    public void ContinuationVolumesAreNumberedAfterTheFirst(string name, int index)
    {
        Assert.Equal(index, ArchiveSetAnalysis.ContinuationIndex(name));
        Assert.Equal(name.ToLowerInvariant(), ArchiveSetAnalysis.ContinuationName("game", index));
    }

    [Theory]
    [InlineData("game.rar")]
    [InlineData("game.r0")]
    [InlineData("game.q00")]
    [InlineData("game.r000")]
    [InlineData("game.bin")]
    public void OtherNamesAreNotContinuationVolumes(string name) => Assert.Null(ArchiveSetAnalysis.ContinuationIndex(name));

    [Fact]
    public void ALongSetRunsOnPastTIntoW()
    {
        // 547 volumes, as a large PS5 release ships them: r00..r99, s.., t.., u.., v.., w46.
        var names = new List<string> { "huge.rar", "huge.sfv" };
        names.AddRange(Enumerable.Range(0, 547).Select(index => ArchiveSetAnalysis.ContinuationName("huge", index)));
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(names));
        Assert.Equal(547, set.Continuations.Count);
        Assert.Equal("huge.w46", set.Continuations[^1].FileName);
        Assert.Empty(set.MissingVolumes);
    }

    [Fact]
    public void Nintendo64RomsAreNotVolumes()
    {
        // .v64 and .z64 are ROM extensions: without a first volume or an r–t volume they form no set.
        Assert.Empty(ArchiveSetAnalysis.FindRarSets(["Mario.z64", "Zelda.v64", "Zelda.sfv"]));
        // A gap that reaches into u is still a gap of a real set.
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(["deep.rar", "deep.u00"]));
        Assert.Equal(300, set.MissingVolumes.Count);
        Assert.Equal("deep.r00", set.MissingVolumes[0]);
    }

    [Fact]
    public void Rar5PartVolumesFormOneSet()
    {
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(
            ["[GROUP]-PPSA00000.part01.rar", "[GROUP]-PPSA00000.part02.rar", "[GROUP]-PPSA00000.part03.rar", "[GROUP]-PPSA00000.part05.rar"]));

        Assert.Equal("[GROUP]-PPSA00000", set.Stem);
        Assert.Equal("[GROUP]-PPSA00000.part01.rar", set.FirstVolume);
        Assert.Equal("[GROUP]-PPSA00000.part01.rar", set.FirstVolumeName);
        Assert.Equal([0, 1, 3], set.Continuations.Select(item => item.Index));
        Assert.Equal(["[GROUP]-PPSA00000.part04.rar"], set.MissingVolumes);
    }

    [Fact]
    public void Rar5PartVolumesWithoutTheFirstNameItInTheirOwnWidth()
    {
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(["game.part002.rar", "game.part003.rar"]));
        Assert.Null(set.FirstVolume);
        Assert.Equal("game.part001.rar", set.FirstVolumeName);
        Assert.True(ArchiveSetAnalysis.IsVolumeOf("game.part001.rar", "game"));
        Assert.False(ArchiveSetAnalysis.IsVolumeOf("other.part001.rar", "game"));
        Assert.True(ArchiveSetAnalysis.IsVolumeOf("scene.r07", "scene"));
    }

    [Fact]
    public void ARar4PartVolumeIsTheFirstOnlyAsPartOne()
    {
        // Old archivers set the volume flag but not the first-volume flag on any volume.
        byte[] header = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0x00, 0x00, 0x73, 0x01, 0x00, 0x0D, 0x00];
        Assert.Equal(ArchiveSetAnalysis.FirstVolume, ArchiveSetAnalysis.ReadRarVolumeRole(header, "game.part1.rar"));
        Assert.Equal(ArchiveSetAnalysis.ContinuationVolume, ArchiveSetAnalysis.ReadRarVolumeRole(header, "game.part2.rar"));
        Assert.Equal(ArchiveSetAnalysis.FirstVolume, ArchiveSetAnalysis.ReadRarVolumeRole(header, "game.rar"));
    }

    [Theory]
    [InlineData("fg-01.bin", true)]
    [InlineData("fg-selective-english.bin", true)]
    [InlineData("fg-optional-bonus.bin", true)]
    [InlineData("elamigos-1.bin", true)]
    [InlineData("data1.bin", false)]
    [InlineData("fg-01.bin.partial", false)]
    [InlineData("track 01.bin", false)]
    public void RepackPayloadsAreRecognisedByName(string name, bool payload) =>
        Assert.Equal(payload, WindowsPackageAnalysis.IsRepackPayload(name));

    [Fact]
    public void ASceneReleaseFolderIsOneCompleteSetWithItsNotes()
    {
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(
            ["dir/duplex-game.rar", "dir/duplex-game.r00", "dir/duplex-game.r01", "dir/duplex-game.r02", "dir/duplex-game.sfv", "dir/duplex.nfo"]));

        Assert.Equal("duplex-game", set.Stem);
        Assert.Equal("duplex-game.rar", set.FirstVolume);
        Assert.Equal([0, 1, 2], set.Continuations.Select(item => item.Index));
        // The group's note is named after the group, not the set; in a one-set folder it still belongs.
        Assert.Equal(["duplex-game.sfv", "duplex.nfo"], set.Sidecars);
        Assert.Empty(set.MissingVolumes);
    }

    [Fact]
    public void AGapInTheNumberingNamesTheMissingVolumes()
    {
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(["a.rar", "a.r00", "a.r01", "a.r04"]));
        Assert.Equal(["a.r02", "a.r03"], set.MissingVolumes);
    }

    [Fact]
    public void AVolumeSeriesRunsFromRIntoSAndT()
    {
        var names = new List<string> { "big.rar" };
        names.AddRange(Enumerable.Range(0, 205).Select(index => ArchiveSetAnalysis.ContinuationName("big", index)));
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(names));
        Assert.Equal(205, set.Continuations.Count);
        Assert.Empty(set.MissingVolumes);
        Assert.Equal("big.t04", set.Continuations[^1].FileName);
    }

    [Fact]
    public void SeveralSetsInOneFolderOnlyClaimTheirOwnNotes()
    {
        var sets = ArchiveSetAnalysis.FindRarSets(["one.rar", "one.r00", "one.sfv", "two.rar", "two.r00", "two.sfv", "group.nfo"]);
        Assert.Equal(2, sets.Count);
        Assert.Equal(["one.sfv"], sets[0].Sidecars);
        Assert.Equal(["two.sfv"], sets[1].Sidecars);
    }

    [Fact]
    public void ALoneArchiveIsNotASet()
    {
        Assert.Empty(ArchiveSetAnalysis.FindRarSets(["single.rar", "readme.txt"]));
        // With a checksum manifest beside it, the manifest and note belong to the archive.
        Assert.Single(ArchiveSetAnalysis.FindRarSets(["single.rar", "single.sfv"]));
    }

    [Fact]
    public void ContinuationsWithoutTheFirstVolumeAreStillOneSet()
    {
        var set = Assert.Single(ArchiveSetAnalysis.FindRarSets(["lost.r00", "lost.r01"]));
        Assert.Null(set.FirstVolume);
        Assert.Equal(2, set.Continuations.Count);
    }

    [Fact]
    public void SfvManifestsListTheirFiles()
    {
        const string text = "; Generated by a checksum tool\r\n; comment line\r\nduplex-game.rar 1A2B3C4D\r\nduplex-game.r00 DEADBEEF\r\nname with spaces.r01 00000000\r\n\r\nbroken line\r\n";
        Assert.Equal(["duplex-game.rar", "duplex-game.r00", "name with spaces.r01"], ArchiveSetAnalysis.ParseSfvNames(text));
    }

    [Theory]
    [InlineData("PC/Game/Verify BIN files before installation.bat", true)]
    [InlineData("PC/Game/Visit the repacker.url", true)]
    [InlineData("PC/Game/setup.ini", true)]
    [InlineData("PC/Game/fg-03.bin.partial", true)]
    [InlineData("PC/Game/game.sfv", true)]
    [InlineData("PC/Game/fg-01.bin", false)]
    [InlineData("PC/Game/setup.exe", false)]
    public void RepackHelperFilesAreRecognisedByName(string path, bool helper) =>
        Assert.Equal(helper, LibraryContentPolicy.IsInstallerHelperFile(path));

    [Fact]
    public void TitleMetadataSidecarsAreRecognisedByName()
    {
        Assert.True(LibraryContentPolicy.IsTitleMetadataSidecar("roms/3ds/Game/metadata.json"));
        Assert.False(LibraryContentPolicy.IsTitleMetadataSidecar("roms/3ds/Game/game.json"));
    }
}
