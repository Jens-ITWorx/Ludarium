using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.UnitTests;

/// <summary>ADR 0101 phase 1: the organisation plan Ludarium proposes. Nothing here moves a file.</summary>
public sealed class RomOrganisationPolicyTests
{
    private static readonly Guid Library = Guid.Parse("11111111-1111-1111-1111-111111111111");

    // ---- scope -------------------------------------------------------------------------------

    [Fact]
    public void OnlyTheRomsTreeIsPlannedAndPcPs4AndPs5AreLeftAlone()
    {
        var mario = Game("Super Mario World");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/smw.sfc", "snes", mario),
            Rom("PC/Doom/doom.exe", "windows", Game("Doom")),
            Rom("roms/ps4/Bloodborne/game.pkg", "ps4", Game("Bloodborne")),
            Rom("roms/ps5/Astro/game.pkg", "ps5", Game("Astro")),
            Rom("roms/pc/Quake/quake.exe", "windows", Game("Quake")),
        ]);

        var move = Assert.Single(plan.Moves);
        Assert.Equal("roms/snes/smw.sfc", move.From);
        Assert.Equal("roms/snes/Super Mario World/smw.sfc", move.To);
        Assert.DoesNotContain(plan.Moves, item => !item.From.StartsWith("roms/", StringComparison.Ordinal));
        Assert.Contains(plan.Review, item => item.Folder == "roms/ps4" && item.Reason.Contains("left alone", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Review, item => item.Folder == "roms/ps5");
        Assert.Contains(plan.Review, item => item.Folder == "roms/pc");
        Assert.DoesNotContain(plan.Summary, item => item.Platform is "ps4" or "ps5" or "windows");
    }

    [Fact]
    public void AFolderThatIsNoConsoleIsLeftAloneAsOneReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/Tools/RetroArch/retroarch.exe", null, null, MediaType.WindowsPackage),
            Rom("roms/Tools/RetroArch/cores/a.dll", null, null, MediaType.Unknown, Confidence.None),
        ]);

        Assert.Empty(plan.Moves);
        var review = Assert.Single(plan.Review);
        Assert.Equal("roms/Tools", review.Folder);
        Assert.Equal(2, review.FileCount);
    }

    // ---- target structure and console folders --------------------------------------------------

    [Fact]
    public void ConsoleFoldersKeepTheirNamesAndFileNamesNeverChange()
    {
        var zelda = Game("The Legend of Zelda: Tears of the Kingdom");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/switch/totk [0100F2C0115B6000][v0].nsp", "switch", zelda),
            Rom("roms/switch 2/Other/other.nsp", "switch2", Game("Other")),
        ]);

        var move = Assert.Single(plan.Moves);
        Assert.Equal("roms/switch/The Legend of Zelda Tears of the Kingdom/totk [0100F2C0115B6000][v0].nsp", move.To);
        Assert.Equal("switch", move.Platform);
        Assert.Equal(zelda.GameId, move.GameId);
        Assert.Contains(plan.Summary, item => item.Platform == "switch2" && item.ConsoleFolder == "switch 2");
    }

    [Fact]
    public void WhenTwoFoldersHoldOnePlatformTheOneWithMostFilesWinsAndTheReasonSaysSo()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/psx/Crash/crash.chd", "psx", Game("Crash Bandicoot")),
            Rom("roms/psx/Spyro/spyro.chd", "psx", Game("Spyro")),
            Rom("roms/PS1/Tekken 3/tekken.chd", "psx", Game("Tekken 3")),
        ]);

        var move = Assert.Single(plan.Moves, item => item.From.StartsWith("roms/PS1/", StringComparison.Ordinal));
        Assert.Equal("roms/psx/Tekken 3/tekken.chd", move.To);
        Assert.Contains("psx", move.Reason, StringComparison.Ordinal);
        Assert.Contains("most", move.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("psx", Assert.Single(plan.Summary).ConsoleFolder);
    }

    [Fact]
    public void AFolderTieIsBrokenDeterministicallyByName()
    {
        var first = RomOrganisationPolicy.Plan([
            Rom("roms/psx/A/a.chd", "psx", Game("A")),
            Rom("roms/PS1/B/b.chd", "psx", Game("B")),
        ]);
        var second = RomOrganisationPolicy.Plan([
            Rom("roms/PS1/B/b.chd", "psx", Game("B")),
            Rom("roms/psx/A/a.chd", "psx", Game("A")),
        ]);

        Assert.Equal("PS1", Assert.Single(first.Summary).ConsoleFolder);
        Assert.Equal(first.Digest, second.Digest);
    }

    [Fact]
    public void FilesAlreadyAtTheirTargetProduceNoMove()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/Super Mario World/smw.sfc", "snes", Game("Super Mario World")),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Empty(plan.Review);
        Assert.Equal(1, Assert.Single(plan.Summary).Files);
    }

    [Fact]
    public void AFolderNamedDifferentlyFromItsTitleIsRenamedAndSubfoldersAreFlattened()
    {
        var game = Game("Chrono Trigger");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/Chrono Trigger (USA)/ct.sfc", "snes", game),
            Rom("roms/snes/Chrono Trigger (USA)/extra/ct-manual.pdf", "snes", null, MediaType.Document, Confidence.Medium),
        ]);

        Assert.Equal(["roms/snes/Chrono Trigger/ct-manual.pdf", "roms/snes/Chrono Trigger/ct.sfc"], plan.Moves.Select(move => move.To));
        Assert.All(plan.Moves, move => Assert.Equal(game.GameId, move.GameId));
    }

    // ---- title sanitising ----------------------------------------------------------------------

    [Theory]
    [InlineData("Zelda: Breath of the Wild", "Zelda Breath of the Wild")]
    [InlineData("AC/DC <Live>?", "AC DC Live")]
    [InlineData("  Pokémon™   Let's Go  ", "Pokémon™ Let's Go")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("Tab\tand\nnewline", "Tab and newline")]
    [InlineData("CON", "CON_")]
    [InlineData("nul.txt", "nul.txt_")]
    [InlineData("??", "")]
    public void TitlesBecomeSafeFolderNames(string title, string expected) =>
        Assert.Equal(expected, RomOrganisationPolicy.SafeFolderName(title));

    [Fact]
    public void AVeryLongTitleIsCutDeterministically()
    {
        var name = RomOrganisationPolicy.SafeFolderName(new string('é', 400));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(name) <= 200);
        Assert.Equal(name, RomOrganisationPolicy.SafeFolderName(new string('é', 400)));
    }

    [Fact]
    public void ATitleWithoutUsableCharactersBecomesAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([Rom("roms/snes/q.sfc", "snes", Game("???"))]);

        Assert.Empty(plan.Moves);
        Assert.Contains("title", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    // ---- groups ------------------------------------------------------------------------------

    [Fact]
    public void ACueSheetMovesWithTheTracksItReferences()
    {
        var game = Game("Final Fantasy VII");
        var sheet = Guid.NewGuid();
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/psx/ff7.cue", "psx", game, MediaType.DiscDescriptor, bundles: [Bundle(sheet, BundleKind.CueBin, "descriptor", "explicit descriptor")]),
            Rom("roms/psx/ff7 (Track 1).bin", "psx", Game("ff7 (Track 1)"), MediaType.DiscImage, bundles: [Bundle(sheet, BundleKind.CueBin, "track", "ff7 (Track 1).bin")]),
            Rom("roms/psx/ff7 (Track 2).bin", "psx", null, MediaType.DiscImage, bundles: [Bundle(sheet, BundleKind.CueBin, "track", "ff7 (Track 2).bin")]),
        ]);

        Assert.Equal(3, plan.Moves.Count);
        Assert.All(plan.Moves, move => Assert.StartsWith("roms/psx/Final Fantasy VII/", move.To, StringComparison.Ordinal));
        Assert.All(plan.Moves, move => Assert.Equal(game.GameId, move.GameId));
    }

    [Fact]
    public void APlaylistMovesWithItsDiscs()
    {
        var game = Game("Metal Gear Solid");
        var list = Guid.NewGuid();
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/psx/mgs.m3u", "psx", game, MediaType.DiscDescriptor, bundles: [Bundle(list, BundleKind.MultiDisc, "descriptor", "explicit descriptor")]),
            Rom("roms/psx/mgs (Disc 1).chd", "psx", Game("mgs (Disc 1)"), MediaType.DiscImage, bundles: [Bundle(list, BundleKind.MultiDisc, "disc", "mgs (Disc 1).chd")]),
            Rom("roms/psx/mgs (Disc 2).chd", "psx", Game("mgs (Disc 2)"), MediaType.DiscImage, bundles: [Bundle(list, BundleKind.MultiDisc, "disc", "mgs (Disc 2).chd")]),
        ]);

        Assert.Equal(3, plan.Moves.Count);
        Assert.All(plan.Moves, move => Assert.StartsWith("roms/psx/Metal Gear Solid/", move.To, StringComparison.Ordinal));
    }

    [Fact]
    public void APlaylistThatRefersIntoSubfoldersIsNotFlattened()
    {
        var game = Game("Metal Gear Solid");
        var list = Guid.NewGuid();
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/psx/MGS (USA)/mgs.m3u", "psx", game, MediaType.DiscDescriptor, bundles: [Bundle(list, BundleKind.MultiDisc, "descriptor", "explicit descriptor")]),
            Rom("roms/psx/MGS (USA)/Disc 1/mgs1.chd", "psx", null, MediaType.DiscImage, bundles: [Bundle(list, BundleKind.MultiDisc, "disc", "Disc 1/mgs1.chd")]),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Contains("subfolder", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASwitchBaseGameKeepsItsUpdatesAndDlcInOneFolder()
    {
        var game = Game("Animal Crossing New Horizons");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/switch/Animal Crossing New Horizons [01006F8002326000][v0].xci", "switch", game, MediaType.DiscImage, Confidence.Deterministic),
            Rom("roms/switch/Animal Crossing update [01006F8002326800][v1769472].nsp", "switch", Game("Animal Crossing update"), MediaType.DiscImage, Confidence.Deterministic),
            Rom("roms/switch/Happy Home Paradise [01006F80023273E8][v0].nsp", "switch", Game("Happy Home Paradise"), MediaType.DiscImage, Confidence.Deterministic),
        ]);

        Assert.Equal(3, plan.Moves.Count);
        Assert.All(plan.Moves, move => Assert.StartsWith("roms/switch/Animal Crossing New Horizons/", move.To, StringComparison.Ordinal));
        Assert.All(plan.Moves, move => Assert.Equal(game.GameId, move.GameId));
    }

    [Fact]
    public void ASwitchUpdateWithoutItsBaseGameIsAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/switch/Animal Crossing update [01006F8002326800][v1769472].nsp", "switch", Game("Animal Crossing update"), MediaType.DiscImage, Confidence.Deterministic),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Contains("base game", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SidecarFilesMoveWithTheirGame()
    {
        var game = Game("Sonic the Hedgehog");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/genesis/sonic.md", "genesis", game),
            Rom("roms/genesis/sonic.nfo", "genesis", Game("sonic.nfo"), MediaType.Unknown, Confidence.None),
            Rom("roms/genesis/sonic.sfv", "genesis", null, MediaType.Unknown, Confidence.None),
            Rom("roms/genesis/sonic.txt", "genesis", null, MediaType.Document, Confidence.Medium),
        ]);

        Assert.Equal(4, plan.Moves.Count);
        Assert.All(plan.Moves, move => Assert.StartsWith("roms/genesis/Sonic the Hedgehog/", move.To, StringComparison.Ordinal));
    }

    [Fact]
    public void ASidecarWithoutAGameBesideItIsAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/genesis/orphan.nfo", "genesis", null, MediaType.Unknown, Confidence.None),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Single(plan.Review);
    }

    [Fact]
    public void WhenOneMemberOfAGroupCannotBePlacedTheWholeGroupIsReviewed()
    {
        var game = Game("Final Fantasy VII");
        var sheet = Guid.NewGuid();
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/psx/ff7.cue", "psx", game, MediaType.DiscDescriptor, bundles: [Bundle(sheet, BundleKind.CueBin, "descriptor", "explicit descriptor")]),
            Rom("roms/psx/ff7.bin", "psx", null, MediaType.Unknown, Confidence.Low, bundles: [Bundle(sheet, BundleKind.CueBin, "track", "ff7.bin")]),
        ]);

        Assert.Empty(plan.Moves);
        var review = Assert.Single(plan.Review);
        Assert.Equal(2, review.FileCount);
    }

    // ---- not moved -----------------------------------------------------------------------------

    [Fact]
    public void AFileWithoutALinkedGameIsAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([Rom("roms/snes/unknown.sfc", "snes", null)]);

        Assert.Empty(plan.Moves);
        Assert.Contains("no game", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AFolderGameIsFoundThroughAnyLinkedFileInTheFolder()
    {
        var game = Game("Super Metroid");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/Metroid 3/a.sfc", "snes", game),
            Rom("roms/snes/Metroid 3/b.sfc", "snes", null),
        ]);

        Assert.Equal(2, plan.Moves.Count);
        Assert.All(plan.Moves, move => Assert.StartsWith("roms/snes/Super Metroid/", move.To, StringComparison.Ordinal));
    }

    [Fact]
    public void ALowConfidencePlatformIsAReviewEntryUnlessTheOwnerSetIt()
    {
        var uncertain = RomOrganisationPolicy.Plan([Rom("roms/snes/odd.gb", "snes", Game("Odd"), MediaType.Unknown, Confidence.Low)]);
        Assert.Empty(uncertain.Moves);
        Assert.Contains("not certain", Assert.Single(uncertain.Review).Reason, StringComparison.OrdinalIgnoreCase);

        var owner = RomOrganisationPolicy.Plan([Rom("roms/snes/odd.gb", "snes", Game("Odd"), MediaType.Unknown, Confidence.Low) with { ManualPlatform = true }]);
        Assert.Single(owner.Moves);
    }

    [Fact]
    public void AFileOfAnotherPlatformInsideAConsoleFolderIsAReviewEntry()
    {
        var game = Game("Tetris");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/Tetris/tetris.sfc", "snes", game),
            Rom("roms/snes/Tetris/tetris.gb", "gb", null, MediaType.Rom, Confidence.Deterministic),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Contains("gb", Assert.Single(plan.Review).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OneGameOnTwoConsolesMovesIntoEachConsoleFolderOnItsOwn()
    {
        var game = Game("Tetris");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/gb/tetris.gb", "gb", game),
            Rom("roms/nes/tetris.nes", "nes", game),
        ]);

        Assert.Equal(["roms/gb/Tetris/tetris.gb", "roms/nes/Tetris/tetris.nes"], plan.Moves.Select(move => move.To));
    }

    [Fact]
    public void AFolderHoldingTwoGamesIsAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/Pack/a.sfc", "snes", Game("Game A")),
            Rom("roms/snes/Pack/b.sfc", "snes", Game("Game B")),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Contains("several games", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TwoFilesLandingOnOnePathAreBothReviewed()
    {
        var game = Game("Mario Kart");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/mk.sfc", "snes", game),
            Rom("roms/snes/Mario Kart (USA)/mk.sfc", "snes", game),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Equal(2, plan.Review.Count);
        Assert.All(plan.Review, item => Assert.Contains("same path", item.Reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ATargetOccupiedByAnotherFileIsAReviewEntry()
    {
        var game = Game("Mario Kart");
        var other = Game("Other");
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/mk.sfc", "snes", game),
            // A file already sits at the target and belongs to another, uncertain group.
            Rom("roms/snes/Mario Kart/mk.sfc", "snes", other, MediaType.Unknown, Confidence.Low),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Contains(plan.Review, item => item.Files.Any(file => file.Path == "roms/snes/mk.sfc"));
    }

    [Fact]
    public void TwoGamesWhoseTitlesFoldToOneFolderAreBothReviewed()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/a.sfc", "snes", Game("Zelda: Link")),
            Rom("roms/snes/b.sfc", "snes", Game("Zelda Link")),
        ]);

        Assert.Empty(plan.Moves);
        Assert.Equal(2, plan.Review.Count);
        Assert.All(plan.Review, item => Assert.Contains("share", item.Reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnArchiveHoldingSeveralGamesIsAReviewEntry()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/collection.zip", "snes", Game("Collection"), MediaType.Archive) with { ArchiveImages = 4 },
            Rom("roms/n64/mario.zip", "n64", Game("Super Mario 64"), MediaType.Archive) with { ArchiveImages = 1 },
        ]);

        var move = Assert.Single(plan.Moves);
        Assert.Equal("roms/n64/Super Mario 64/mario.zip", move.To);
        Assert.Contains("several games", Assert.Single(plan.Review).Reason, StringComparison.OrdinalIgnoreCase);
    }

    // ---- determinism and the digest -------------------------------------------------------------

    [Fact]
    public void ThePlanIsSortedAndItsDigestDependsOnlyOnItsContent()
    {
        RomFact[] facts = [
            Rom("roms/snes/b.sfc", "snes", Game("B")),
            Rom("roms/gb/a.gb", "gb", Game("A")),
            Rom("roms/snes/a.sfc", "snes", Game("A2")),
            Rom("roms/snes/x.sfc", "snes", null),
        ];
        var first = RomOrganisationPolicy.Plan(facts);
        var second = RomOrganisationPolicy.Plan(facts.Reverse());

        Assert.Equal(first.Digest, second.Digest);
        Assert.Matches("^[0-9a-f]{64}$", first.Digest);
        Assert.Equal(first.Moves.Select(move => move.To), second.Moves.Select(move => move.To));
        Assert.Equal(["gb", "snes", "snes"], first.Moves.Select(move => move.Platform));

        var changed = RomOrganisationPolicy.Plan([.. facts.Take(3), Rom("roms/snes/y.sfc", "snes", Game("Y"))]);
        Assert.NotEqual(first.Digest, changed.Digest);
    }

    [Fact]
    public void APlatformFilterPlansOnlyThatPlatform()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/b.sfc", "snes", Game("B")),
            Rom("roms/gb/a.gb", "gb", Game("A")),
            Rom("roms/Tools/x.exe", null, null, MediaType.WindowsPackage),
        ], "gb");

        Assert.Equal("gb", Assert.Single(plan.Moves).Platform);
        Assert.Empty(plan.Review);
        Assert.Equal("gb", Assert.Single(plan.Summary).Platform);
    }

    [Fact]
    public void TheSummaryCountsFilesMovesAndReviewPerConsole()
    {
        var plan = RomOrganisationPolicy.Plan([
            Rom("roms/snes/a.sfc", "snes", Game("A")),
            Rom("roms/snes/b.sfc", "snes", null),
            Rom("roms/snes/C/c.sfc", "snes", Game("C")),
        ]);

        var summary = Assert.Single(plan.Summary);
        Assert.Equal((3, 1, 1), (summary.Files, summary.Moves, summary.Review));
    }

    [Fact]
    public async Task ThePlannerReadsTheCatalogInBoundedPagesAndMatchesThePurePlan()
    {
        var facts = Enumerable.Range(0, 25).Select(index => Rom($"roms/snes/game{index:00}.sfc", "snes", Game($"Game {index:00}")))
            .Append(Rom("roms/gb/a.gb", "gb", Game("A"))).ToArray();
        var store = new PagedStore(facts);
        var planner = new RomOrganisationPlanner(store, pageSize: 10);

        var plan = await planner.BuildAsync(null, CancellationToken.None);

        Assert.Equal(RomOrganisationPolicy.Plan(facts).Digest, plan.Digest);
        Assert.All(store.PageSizes, size => Assert.True(size <= 10));
        Assert.True(store.PageSizes.Count >= 3);
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static RomGameLink Game(string title) =>
        new(StableId(title), title);

    private static Guid StableId(string value) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static RomBundleLink Bundle(Guid id, BundleKind kind, string role, string reference) => new(id, kind, role, reference);

    private static RomFact Rom(string path, string? platform, RomGameLink? game, MediaType mediaType = MediaType.Rom,
        Confidence confidence = Confidence.Medium, IReadOnlyList<RomBundleLink>? bundles = null) =>
        new(StableId(path), Library, path,
            ArtifactState.Present, mediaType, confidence, platform, false, game is null ? [] : [game], bundles ?? []);

    private sealed class PagedStore(IReadOnlyList<RomFact> facts) : IRomOrganisationStore
    {
        public List<int> PageSizes { get; } = [];

        public Task<IReadOnlyList<RomFolderCount>> CountRomFoldersAsync(CancellationToken cancellationToken) =>
            Task.FromResult(RomOrganisationPolicy.CountFolders(facts));

        public Task<IReadOnlyList<RomFact>> ListRomFactsAsync(Guid libraryId, IReadOnlyList<string> folders, string? afterPath,
            int limit, CancellationToken cancellationToken)
        {
            var page = facts.Where(fact => fact.LibraryId == libraryId && folders.Contains(fact.RelativePath.Split('/')[1]))
                .Where(fact => afterPath is null || string.CompareOrdinal(fact.RelativePath, afterPath) > 0)
                .OrderBy(fact => fact.RelativePath, StringComparer.Ordinal).Take(limit).ToArray();
            PageSizes.Add(page.Length);
            return Task.FromResult<IReadOnlyList<RomFact>>(page);
        }
    }
}
