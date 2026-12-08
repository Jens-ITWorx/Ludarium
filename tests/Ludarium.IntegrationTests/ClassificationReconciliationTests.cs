using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.IntegrationTests;

/// <summary>
/// How a scan answers unknown-content questions through the bundles files belong to, and how it
/// closes questions and findings whose condition no longer holds.
/// </summary>
/// <remarks>
/// Every fixture is synthesized in memory (<see cref="SyntheticLibrary"/>); the scan only reads.
/// </remarks>
public sealed class ClassificationReconciliationTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task ASceneRarSetIsOneArchiveGroupWithoutAnyUnknownQuestion()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRarSet("PS5/Synthetic.Racer.PS5-DUPLEX", "duplex-racer", 12);

        await ScanAsync(store, coordinator, root, "first");

        var artifacts = await AllAsync(store);
        Assert.DoesNotContain(artifacts, item => item.MediaType == MediaType.Unknown);
        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleKind.ArchiveGroup, bundle.Kind);
        Assert.Equal(BundleState.Complete, bundle.State);
        Assert.Equal(1, bundle.Members.Count(member => member.Role == "first-volume"));
        Assert.Equal(12, bundle.Members.Count(member => member.Role == "continuation-volume"));
        Assert.Contains(bundle.Members, member => member.Role == "manifest");
        Assert.Contains(bundle.Members, member => member.Role == "notes");
        Assert.Empty(await store.ListReviewsAsync(None));
        Assert.DoesNotContain(await store.ListFindingsAsync(None), finding => finding.Category == HealthRules.UnknownContentCategory);

        // Volumes are archives by their own marker; only the first keeps the folder's platform.
        var first = artifacts.Single(item => item.RelativePath.EndsWith(".rar", StringComparison.Ordinal));
        Assert.Equal(("ps5", MediaType.Archive), (first.Platform, first.MediaType));
        Assert.All(artifacts.Where(item => ArchiveSetAnalysis.ContinuationIndex(item.RelativePath) is not null),
            item => Assert.Equal((MediaType.Archive, (string?)null), (item.MediaType, item.Platform)));
        // The notes are support content, with the bundle membership as their evidence.
        foreach (var sidecar in artifacts.Where(item => item.RelativePath.EndsWith(".sfv", StringComparison.Ordinal) || item.RelativePath.EndsWith(".nfo", StringComparison.Ordinal)))
        {
            Assert.Equal((ArtifactState.Ignored, MediaType.SupportFile), (sidecar.State, sidecar.MediaType));
            Assert.Contains(store.EvidenceFor(sidecar.Id), item => item.Kind == "bundle.member" &&
                item.Value.StartsWith("ArchiveGroup:", StringComparison.Ordinal) && item.Source == "bundle-membership");
        }

        // A rescan finds nothing new and rewrites nothing.
        var versions = artifacts.ToDictionary(item => item.Id, item => item.Version);
        await ScanAsync(store, coordinator, root, "second");
        Assert.All(await AllAsync(store), item => Assert.Equal(versions[item.Id], item.Version));
    }

    [Fact]
    public async Task AGapInTheSetRaisesOneReviewForTheSetAndNoneForItsFiles()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRarSet("PS5/Broken.PS5-DUPLEX", "broken", 6, skip: [2, 3]);

        await ScanAsync(store, coordinator, root, "gap");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Contains("Volume broken.r02 is missing.", bundle.Findings);
        Assert.Contains("Volume broken.r03 is missing.", bundle.Findings);
        var review = Assert.Single(await store.ListReviewsAsync(None));
        Assert.Equal(("Incomplete bundle", ReviewState.Open), (review.Reason, review.State));
    }

    [Fact]
    public async Task AVolumeTheManifestListsButTheFolderLacksMakesTheSetIncomplete()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        // The last volume is gone: no gap in the numbering, only the checksum manifest knows it existed.
        files.AddRarSet("roms/psp/Tail.Loss.PSP-SYNTH", "tail", 5, skip: [4]);

        await ScanAsync(store, coordinator, root, "manifest");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Equal(["Volume tail.r04 is missing."], bundle.Findings);
    }

    [Fact]
    public async Task ContinuationVolumesWithoutTheirFirstVolumeAreCoveredByTheSetReview()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        // Continuation slices whose header is not readable as RAR and whose first volume is gone.
        files.Add("Games/Orphan/orphan.r00", "slice-0");
        files.Add("Games/Orphan/orphan.r01", "slice-1");

        await ScanAsync(store, coordinator, root, "orphan");

        Assert.All(await AllAsync(store), item => Assert.Equal(MediaType.Unknown, item.MediaType));
        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Contains("First volume orphan.rar is missing.", bundle.Findings);
        var review = Assert.Single(await store.ListReviewsAsync(None));
        Assert.Equal("Incomplete bundle", review.Reason);
    }

    [Fact]
    public async Task ARarNameWithoutTheMarkerIsNotTheHeadOfASet()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.Add("Games/Fake/fake.rar", "not an archive");
        files.Add("Games/Fake/fake.r00", "not an archive either");

        await ScanAsync(store, coordinator, root, "fake");

        Assert.Empty(await store.ListBundlesAsync(None));
        Assert.Equal(2, (await store.ListReviewsAsync(None)).Count(item => item.Reason == "Unknown content"));
    }

    [Fact]
    public async Task ACompleteRepackClassifiesItsPayloadsAndHelpersWithoutQuestions()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.AddRepack("PC/Synthetic Quest [FitGirl Repack]", 4);

        await ScanAsync(store, coordinator, root, "repack");

        var artifacts = await AllAsync(store);
        Assert.DoesNotContain(artifacts, item => item.MediaType == MediaType.Unknown);
        Assert.Empty(await store.ListReviewsAsync(None));
        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal((BundleKind.WindowsInstaller, BundleState.Complete), (bundle.Kind, bundle.State));
        foreach (var payload in artifacts.Where(item => item.RelativePath.EndsWith(".bin", StringComparison.Ordinal)))
        {
            Assert.Equal((MediaType.WindowsPackage, "windows", ArtifactState.Present), (payload.MediaType, payload.Platform, payload.State));
            Assert.Contains(store.EvidenceFor(payload.Id), item => item.Kind == "bundle.member" && item.Value.StartsWith("WindowsInstaller:required payload:", StringComparison.Ordinal));
        }
        foreach (var helper in artifacts.Where(item => LibraryContentPolicy.IsInstallerHelperFile(item.RelativePath)))
        {
            Assert.Equal((MediaType.SupportFile, ArtifactState.Ignored), (helper.MediaType, helper.State));
            Assert.Contains(bundle.Members, member => member.ArtifactId == helper.Id && member.Role == "support" && !member.Required);
        }
    }

    [Fact]
    public async Task AnIncompleteRepackRaisesOneReviewForTheBundle()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.AddRepack("PC/Gap Game [FitGirl Repack]", 4);
        files.Remove("PC/Gap Game [FitGirl Repack]/fg-02.bin");

        await ScanAsync(store, coordinator, root, "incomplete-repack");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Contains("Numbered installer payload 2 is missing.", bundle.Findings);
        // Only members of a complete bundle are classified by their role; the others stay Unknown and
        // are covered by the bundle's review instead of a question each.
        var review = Assert.Single(await store.ListReviewsAsync(None));
        Assert.Equal(("Incomplete bundle", ReviewState.Open), (review.Reason, review.State));
        var payload = (await AllAsync(store)).Single(item => item.RelativePath.EndsWith("/fg-01.bin", StringComparison.Ordinal));
        Assert.Equal(MediaType.Unknown, payload.MediaType);
    }

    [Fact]
    public async Task ARepackWithoutItsInstallerIsOneIncompleteBundle()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.AddRepack("PC/Half Download [FitGirl Repack]", 3);
        files.Remove("PC/Half Download [FitGirl Repack]/setup.exe");

        await ScanAsync(store, coordinator, root, "no-installer");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal((BundleKind.WindowsInstaller, BundleState.Incomplete), (bundle.Kind, bundle.State));
        Assert.Contains("No installer was found beside the repack payloads.", bundle.Findings);
        Assert.DoesNotContain(bundle.Members, member => member.Role == "bootstrapper");
        var review = Assert.Single(await store.ListReviewsAsync(None), item => item.State == ReviewState.Open);
        Assert.Equal("Incomplete bundle", review.Reason);
        // The helpers are support content whatever the state of the payloads.
        Assert.All((await AllAsync(store)).Where(item => LibraryContentPolicy.IsInstallerHelperFile(item.RelativePath)),
            helper => Assert.Equal((MediaType.SupportFile, ArtifactState.Ignored), (helper.MediaType, helper.State)));
    }

    [Fact]
    public async Task TheOnlyExecutableBesideElAmigosPayloadsIsTheInstaller()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        const string directory = "PC/Synthetic Saga [Repack]/Synthetic.Saga_Patch_1-ElAmigos";
        files.Add($"{directory}/Synthetic Saga update 07.11.2024.exe", "MZ-synthetic-patch"u8.ToArray());
        files.Add($"{directory}/elamigos-1.bin", "patch payload");

        await ScanAsync(store, coordinator, root, "elamigos");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal((BundleKind.WindowsInstaller, BundleState.Complete), (bundle.Kind, bundle.State));
        Assert.Contains(bundle.Members, member => member.Role == "bootstrapper" && member.Evidence == "only executable beside repack payloads");
        var payload = (await AllAsync(store)).Single(item => item.RelativePath.EndsWith("elamigos-1.bin", StringComparison.Ordinal));
        Assert.Equal(MediaType.WindowsPackage, payload.MediaType);
        Assert.DoesNotContain(await store.ListReviewsAsync(None), item => item.State == ReviewState.Open);
    }

    [Fact]
    public async Task TwoUnnamedExecutablesBesideRepackPayloadsAreNotGuessed()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        const string directory = "PC/Two Tools";
        files.Add($"{directory}/first.exe", "MZ-one"u8.ToArray());
        files.Add($"{directory}/second.exe", "MZ-two"u8.ToArray());
        files.Add($"{directory}/elamigos-1.bin", "payload");

        await ScanAsync(store, coordinator, root, "two-exes");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Contains("No installer was found beside the repack payloads.", bundle.Findings);
    }

    [Fact]
    public async Task ALongSceneSetRunsIntoTheUToZSeries()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRarSet("PS5/Huge.Adventure.PS5-DUPLEX", "duplex-huge", 330);

        await ScanAsync(store, coordinator, root, "long-set");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Complete, bundle.State);
        Assert.Equal(330, bundle.Members.Count(member => member.Role == "continuation-volume"));
        Assert.Contains(bundle.Members, member => member.Evidence == "volume 330 of the duplex-huge set by name");
        Assert.DoesNotContain(await AllAsync(store), item => item.MediaType == MediaType.Unknown);
        Assert.Empty(await store.ListReviewsAsync(None));
    }

    [Fact]
    public async Task Nintendo64RomsAreNeverTreatedAsVolumes()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.Add("roms/n64/Synthetic Racer.z64", "synthetic n64 rom");
        files.Add("roms/n64/Synthetic Golf.v64", "synthetic n64 rom");

        await ScanAsync(store, coordinator, root, "n64");

        Assert.Empty(await store.ListBundlesAsync(None));
        Assert.DoesNotContain(await store.ListReviewsAsync(None), item => item.Reason == "Incomplete bundle");
    }

    [Fact]
    public async Task ARar5PartSetIsOneArchiveGroup()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRar5PartSet("PS5/Synthetic Kick 26", "[SYNTH]-PPSA00001", 8);

        await ScanAsync(store, coordinator, root, "rar5");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal((BundleKind.ArchiveGroup, BundleState.Complete, "[SYNTH]-PPSA00001"), (bundle.Kind, bundle.State, bundle.Name));
        Assert.Equal(1, bundle.Members.Count(member => member.Role == "first-volume"));
        Assert.Equal(7, bundle.Members.Count(member => member.Role == "continuation-volume"));
        Assert.All(await AllAsync(store), item => Assert.Equal(MediaType.Archive, item.MediaType));
        Assert.Empty(await store.ListReviewsAsync(None));
    }

    [Fact]
    public async Task ARar5PartSetWithoutItsFirstVolumeNamesIt()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRar5PartSet("PS5/Partial", "partial", 4, skip: [1, 3]);

        await ScanAsync(store, coordinator, root, "rar5-gap");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal(BundleState.Incomplete, bundle.State);
        Assert.Contains("First volume partial.part01.rar is missing.", bundle.Findings);
        Assert.Contains("Volume partial.part03.rar is missing.", bundle.Findings);
    }

    [Fact]
    public async Task AnExtractedConsoleTitleFolderIsOneQuestion()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        const string title = "PS5/Synthetic Galaxy PS5/Synthetic Galaxy";
        files.Add($"{title}/eboot.bin", "synthetic executable, never run");
        files.Add($"{title}/Chunks.dat", "chunks");
        files.Add($"{title}/engine.ini.scrambled", "scrambled");
        files.Add($"{title}/Engine.Render.prx", "module");
        files.Add($"{title}/sce_sys/param.json", "{}");
        files.Add($"{title}/Media/level1", "level");
        files.Add($"{title}/Media/StreamingAssets/music.bank", "bank");
        files.Add($"{title}/sce_module/libc.prx", "module");
        // An eboot.bin without the title's system folders is not recognised.
        files.Add("PS5/Loose/eboot.bin", "loose");

        await ScanAsync(store, coordinator, root, "extracted");

        var bundle = Assert.Single(await store.ListBundlesAsync(None));
        Assert.Equal((BundleKind.ExtractedTitle, BundleState.Unverified, "Synthetic Galaxy"), (bundle.Kind, bundle.State, bundle.Name));
        Assert.Equal(6, bundle.Members.Count);
        Assert.Equal(5, bundle.Members.Count(member => member.Evidence == "file in the title folder"));
        Assert.Contains(bundle.Members, member => member.Role == "executable" && member.Evidence == "eboot.bin beside sce_sys");
        var open = (await store.ListReviewsAsync(None)).Where(item => item.State == ReviewState.Open).ToArray();
        Assert.Equal(2, open.Length);
        Assert.Contains(open, item => item.Id == ReviewIdentity.ExtractedTitle(bundle.Id) && item.Reason == "Extracted console title");
        Assert.Contains(open, item => item.Reason == "Unknown content" && item.PayloadJson.Contains("PS5/Loose/eboot.bin", StringComparison.Ordinal));

        // A rescan raises the same single question again rather than a second one.
        await ScanAsync(store, coordinator, root, "extracted-again");
        Assert.Equal(2, (await store.ListReviewsAsync(None)).Count(item => item.State == ReviewState.Open));
    }

    [Fact]
    public async Task MetadataBesideAnArchived3dsTitleIsSupportContent()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.Add("roms/3ds/Synthetic Leaf/Synthetic Leaf.zip", SyntheticZip());
        files.Add("roms/3ds/Synthetic Leaf/metadata.json", "{\"title\":\"Synthetic Leaf\"}");

        await ScanAsync(store, coordinator, root, "3ds-archive");

        var artifacts = await AllAsync(store);
        var archive = artifacts.Single(item => item.RelativePath.EndsWith(".zip", StringComparison.Ordinal));
        Assert.Equal((MediaType.Archive, "3ds"), (archive.MediaType, archive.Platform));
        var sidecar = artifacts.Single(item => item.RelativePath.EndsWith("metadata.json", StringComparison.Ordinal));
        Assert.Equal((MediaType.SupportFile, ArtifactState.Ignored), (sidecar.MediaType, sidecar.State));
        Assert.Contains(store.EvidenceFor(sidecar.Id), item => item.Value == "title-metadata:Synthetic Leaf.zip");
    }

    [Fact]
    public async Task CrackAndChecksumFoldersOfARepackAreSupportContent()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.Add("PC/Synthetic Wastes [FitGirl Repack]/Update.AiO/Cracks/GROUP/steam_emu.ini", "[synthetic]");
        files.Add("PC/Synthetic Wastes [FitGirl Repack]/Update.AiO/SFVs/update.sfv", "update.bin 00000000");

        await ScanAsync(store, coordinator, root, "cracks");

        Assert.All(await AllAsync(store), item => Assert.Equal((MediaType.SupportFile, ArtifactState.Ignored), (item.MediaType, item.State)));
        Assert.Empty(await store.ListReviewsAsync(None));
    }

    private static byte[] SyntheticZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("Synthetic Leaf.3ds").Open()))
            writer.Write("synthetic 3ds rom");
        return buffer.ToArray();
    }

    [Fact]
    public async Task TracksOfACompleteCueSheetAreDiscImagesEvenWithoutAPlatformFolder()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.AddCueDisc("Collections/Disc Classics/Synthetic Disc", "Synthetic Disc");

        await ScanAsync(store, coordinator, root, "cue");

        var tracks = (await AllAsync(store)).Where(item => item.RelativePath.EndsWith(".bin", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, tracks.Length);
        Assert.All(tracks, track => Assert.Equal(MediaType.DiscImage, track.MediaType));
        Assert.All(tracks, track => Assert.Contains(store.EvidenceFor(track.Id), item => item.Value.StartsWith("CueBin:track:", StringComparison.Ordinal)));
        Assert.Empty(await store.ListReviewsAsync(None));
    }

    [Fact]
    public async Task MetadataBesideARecognised3dsTitleIsSupportContent()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.Add("roms/3ds/Synthetic Kart/Synthetic Kart.cia", "synthetic-cia");
        files.Add("roms/3ds/Synthetic Kart/metadata.json", "{\"title\":\"Synthetic Kart\"}");
        files.Add("roms/3ds/Loose/metadata.json", "{}");

        await ScanAsync(store, coordinator, root, "3ds");

        var artifacts = await AllAsync(store);
        var sidecar = artifacts.Single(item => item.RelativePath == "roms/3ds/Synthetic Kart/metadata.json");
        Assert.Equal((MediaType.SupportFile, ArtifactState.Ignored), (sidecar.MediaType, sidecar.State));
        Assert.Contains(store.EvidenceFor(sidecar.Id), item => item.Kind == "content.role" && item.Value == "title-metadata:Synthetic Kart.cia");
        // Without a recognised title beside it the document is still a question.
        var loose = artifacts.Single(item => item.RelativePath == "roms/3ds/Loose/metadata.json");
        Assert.Equal(MediaType.Unknown, loose.MediaType);
        Assert.Single(await store.ListReviewsAsync(None));
    }

    [Fact]
    public async Task ARescanReclassifiesLegacyUnknownFilesAndClosesTheirQuestionsAndFindings()
    {
        var (store, files, root, coordinator) = await CreateAsync("Consoles");
        files.AddRarSet("PS5/Legacy.PS5-DUPLEX", "legacy", 2);
        files.Add("PS5/Dump/eboot.scrambled", "leftover");
        // The catalog as an earlier version left it: every file Unknown, hashed, with a randomly
        // identified review and an unknown-content finding.
        foreach (var path in files.Paths)
        {
            var artifact = new Artifact(Guid.NewGuid(), root.Id, path, files[path].Length, files.ModifiedAt, ArtifactState.Present,
                MediaType.Unknown, Confidence.None, Guid.NewGuid(), files.ModifiedAt, files.ModifiedAt, null, "ps5", 1, new string('0', 64));
            await store.UpsertArtifactAsync(artifact, null, [], None);
            await store.AddReviewAsync(new(Guid.NewGuid(), "Unknown content", Severity.Notice, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, artifact.RelativePath }), files.ModifiedAt), None);
            await store.AddFindingAsync(new(ReviewIdentity.UnknownContentFinding(artifact.Id), HealthRules.UnknownContentCategory, Severity.Notice,
                HealthRules.UnknownContent.Message, artifact.Id, null, files.ModifiedAt), None);
        }

        await ScanAsync(store, coordinator, root, "rescan");

        var artifacts = await AllAsync(store);
        var leftover = artifacts.Single(item => item.RelativePath == "PS5/Dump/eboot.scrambled");
        Assert.Equal([leftover.Id], artifacts.Where(item => item.MediaType == MediaType.Unknown).Select(item => item.Id));
        // The unchanged bytes were not hashed again.
        Assert.All(artifacts, item => Assert.Equal(new string('0', 64), item.Sha256));
        var open = (await store.ListReviewsAsync(None)).Where(item => item.State == ReviewState.Open).ToArray();
        Assert.Single(open);
        Assert.Contains(leftover.Id.ToString(), open[0].PayloadJson, StringComparison.Ordinal);
        Assert.All((await store.ListReviewsAsync(None)).Where(item => item.State == ReviewState.Resolved),
            item => Assert.StartsWith(ReviewIdentity.SystemResolutionPrefix, item.Resolution));
        var finding = Assert.Single(await store.ListFindingsAsync(None), item => item.Category == HealthRules.UnknownContentCategory);
        Assert.Equal(leftover.Id, finding.ArtifactId);
    }

    [Fact]
    public async Task AnAlreadyIgnoredFileHasItsLeftoverQuestionClosed()
    {
        var (store, files, root, coordinator) = await CreateAsync("Games");
        files.Add("PC/Synthetic Game/redist/vcredist.dat", "support");
        var ignored = new Artifact(Guid.NewGuid(), root.Id, "PC/Synthetic Game/redist/vcredist.dat", 7, files.ModifiedAt,
            ArtifactState.Ignored, MediaType.SupportFile, Confidence.Deterministic, null, files.ModifiedAt, files.ModifiedAt, null, null);
        await store.UpsertArtifactAsync(ignored, null, [], None);
        await store.AddReviewAsync(new(ReviewIdentity.UnknownContent(ignored.Id), "Unknown content", Severity.Notice, ReviewState.Open,
            System.Text.Json.JsonSerializer.Serialize(new { ignored.Id, ignored.RelativePath }), files.ModifiedAt), None);

        await ScanAsync(store, coordinator, root, "ignored");

        var review = Assert.Single(await store.ListReviewsAsync(None));
        Assert.Equal((ReviewState.Resolved, ReviewIdentity.SystemIgnored), (review.State, review.Resolution));
    }

    internal static async Task<(SafeScanTests.MemoryStore Store, SyntheticLibrary Files, LibraryRoot Root, ScanCoordinator Coordinator)> CreateAsync(string name)
    {
        var store = new SafeScanTests.MemoryStore();
        var files = new SyntheticLibrary();
        var root = LibraryRoot.Create(name, Path.Combine(Path.GetTempPath(), "ludarium-synthetic", Guid.NewGuid().ToString("N")), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(root, None);
        return (store, files, root, new ScanCoordinator(store, files, StringComparer.Ordinal));
    }

    internal static async Task<ScanRun> ScanAsync(ILudariumStore store, ScanCoordinator coordinator, LibraryRoot root, string key)
    {
        var scan = await coordinator.RequestAsync(root.Id, ScanMode.Deep, key, None);
        await coordinator.ExecuteAsync(scan.Id, None);
        var finished = (await store.GetScanAsync(scan.Id, None))!;
        Assert.True(finished.State == ScanState.Completed, finished.Error);
        return finished;
    }

    private static async Task<IReadOnlyList<Artifact>> AllAsync(SafeScanTests.MemoryStore store) =>
        (await store.SearchArtifactsAsync(null, 1, 200, None)).Items;
}
