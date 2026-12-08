using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Review-group actions that change what the next scan sees: a folder exclusion must never hide a
/// recognised game, and accepting a platform must settle the content type for good.
/// </summary>
public sealed class ReviewGroupSafetyTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task AFolderExclusionNeverHidesARecognisedGameFromTheNextScan()
    {
        if (!ContainersEnabled) return;
        await using var postgres = await StartAsync("ludarium_exclusion_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var files = new SyntheticLibrary();
        files.Add("roms/nds/Puzzle Town/notes.dat", "unknown support bytes");
        files.Add("roms/nds/Puzzle Town/Puzzle Town.nds", "synthetic nds rom");
        files.Add("roms/nds/Leftovers/cache.dat", "unknown bytes");
        files.Add("PS4/Game/sce_data.bin2", "unknown deep bytes");
        var library = LibraryRoot.Create("Games", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-exclusion")), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(library, None);
        var coordinator = new ScanCoordinator(store, files, StringComparer.Ordinal);
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "first");

        var rom = (await store.FindByPathAsync(library.Id, "roms/nds/Puzzle Town/Puzzle Town.nds", None))!;
        Assert.Equal(MediaType.Rom, rom.MediaType);
        var notes = await UnknownReviewAsync(store, library, "roms/nds/Puzzle Town/notes.dat");

        // The group pattern for the unknown file covers its recognised neighbour: refused, with counts.
        var preview = await store.PreviewFolderExclusionAsync([notes.Id], "roms/nds/*", None);
        Assert.Equal((1, 3, 1, 1), (preview.PreviewedArtifacts, preview.PresentArtifacts, preview.RecognisedArtifacts, preview.UnreviewedUnknownArtifacts));
        Assert.False(preview.Safe);
        var refused = await Assert.ThrowsAsync<FolderExclusionConflictException>(() => store.ApplyReviewGroupActionAsync([notes.Id], 1,
            ReviewBulkAction.ExcludeFolderPattern, null, "roms/nds/*", "operator", None));
        Assert.Equal(1, refused.Preview.RecognisedArtifacts);
        Assert.Empty((await store.GetLibraryAsync(library.Id, None))!.Exclusions ?? []);
        Assert.Equal(ReviewState.Open, (await store.ListReviewsAsync(None)).Single(item => item.Id == notes.Id).State);

        // The game's own folder holds the game as well: also refused.
        await Assert.ThrowsAsync<FolderExclusionConflictException>(() => store.ApplyReviewGroupActionAsync([notes.Id], 1,
            ReviewBulkAction.ExcludeFolderPattern, null, "roms/nds/Puzzle Town/*", "operator", None));

        // A top-level folder is never excluded for a file in a subfolder.
        var deep = await UnknownReviewAsync(store, library, "PS4/Game/sce_data.bin2");
        await Assert.ThrowsAsync<ArgumentException>(() => store.ApplyReviewGroupActionAsync([deep.Id], 1,
            ReviewBulkAction.ExcludeFolderPattern, null, "PS4/*", "operator", None));

        // A folder that holds only the previewed file is excluded, and the next scan reports nothing missing.
        var cache = await UnknownReviewAsync(store, library, "roms/nds/Leftovers/cache.dat");
        Assert.True((await store.PreviewFolderExclusionAsync([cache.Id], "roms/nds/Leftovers/*", None)).Safe);
        var exclusion = await store.ApplyReviewGroupActionAsync([cache.Id], 1, ReviewBulkAction.ExcludeFolderPattern, null, "roms/nds/Leftovers/*", "operator", None);
        Assert.Contains("roms/nds/Leftovers/**", (await store.GetLibraryAsync(library.Id, None))!.Exclusions!);
        await store.UndoReviewOperationAsync(exclusion.Id, "operator", None);
        Assert.Empty((await store.GetLibraryAsync(library.Id, None))!.Exclusions ?? []);
        await store.ApplyReviewGroupActionAsync([cache.Id], 1, ReviewBulkAction.ExcludeFolderPattern, null, "roms/nds/Leftovers/*", "operator", None);
        library = (await store.GetLibraryAsync(library.Id, None))!;
        Assert.Contains("roms/nds/Leftovers/**", library.Exclusions!);
        var excludedFiles = new ExcludingLibrary(files);
        var rescan = await ClassificationReconciliationTests.ScanAsync(store, new ScanCoordinator(store, excludedFiles, StringComparer.Ordinal), library, "after-exclusion");

        Assert.Equal(0, rescan.DeletedItems);
        Assert.Equal(ArtifactState.Present, (await store.FindByPathAsync(library.Id, rom.RelativePath, None))!.State);
        Assert.Equal(ArtifactState.Ignored, (await store.FindByPathAsync(library.Id, "roms/nds/Leftovers/cache.dat", None))!.State);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task AcceptingAPlatformSettlesTheMediaTypeAndSurvivesARescan()
    {
        if (!ContainersEnabled) return;
        await using var postgres = await StartAsync("ludarium_accept_platform_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var files = new SyntheticLibrary();
        // A 3DS cartridge filed under the DS folder: extension and folder disagree, so it is Unknown.
        files.Add("roms/nds/Island Trip.3ds", "synthetic 3ds bytes");
        files.Add("roms/nds/Ambiguous/a.dat", "unknown");
        files.Add("roms/nds/Ambiguous/b.dat", "unknown");
        var library = LibraryRoot.Create("Games", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-accept")), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(library, None);
        var coordinator = new ScanCoordinator(store, files, StringComparer.Ordinal);
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "first");
        var cartridge = await UnknownReviewAsync(store, library, "roms/nds/Island Trip.3ds");

        // Inferred: the extension settles one type once the platform is accepted.
        var operation = await store.ApplyReviewGroupActionAsync([cartridge.Id], 1, ReviewBulkAction.AcceptPlatform, "3ds", null, "operator", None);
        var accepted = (await store.GetArtifactDetailsAsync(cartridge.ArtifactId, None))!;
        Assert.Equal((MediaType.Rom, "3ds"), (accepted.Artifact.MediaType, accepted.Artifact.Platform));
        Assert.Contains(accepted.Evidence, item => item.Kind == "review.bulk-action" && item.Value == "platform:3ds;media-type:Rom");
        Assert.Equal(ReviewState.Resolved, (await store.ListReviewsAsync(None)).Single(item => item.Id == cartridge.Id).State);
        Assert.Equal(MediaType.Rom, (await store.GetArtifactOverrideAsync(cartridge.ArtifactId, None))!.MediaType);

        // Undo restores the unknown record exactly; reapplying is allowed.
        await store.UndoReviewOperationAsync(operation.Id, "operator", None);
        Assert.Equal(MediaType.Unknown, (await store.FindByPathAsync(library.Id, "roms/nds/Island Trip.3ds", None))!.MediaType);
        await store.ApplyReviewGroupActionAsync([cartridge.Id], 1, ReviewBulkAction.AcceptPlatform, "3ds", null, "operator", None);

        // Ambiguous evidence needs an explicit media type.
        var a = await UnknownReviewAsync(store, library, "roms/nds/Ambiguous/a.dat");
        var b = await UnknownReviewAsync(store, library, "roms/nds/Ambiguous/b.dat");
        await Assert.ThrowsAsync<ArgumentException>(() => store.ApplyReviewGroupActionAsync([a.Id, b.Id], 2,
            ReviewBulkAction.AcceptPlatform, "nds", null, "operator", None));
        await store.ApplyReviewGroupActionAsync([a.Id, b.Id], 2, ReviewBulkAction.AcceptPlatform, "nds", null, "operator", None, MediaType.Rom);

        // A rescan, including one that reads the bytes again, keeps the operator's decision.
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "rescan");
        await using (var touch = dataSource.CreateCommand("UPDATE artifacts SET data=jsonb_set(data,'{contentBlobId}','null'::jsonb)"))
            await touch.ExecuteNonQueryAsync(None);
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "full-rescan");
        foreach (var path in files.Paths)
        {
            var artifact = (await store.FindByPathAsync(library.Id, path, None))!;
            Assert.NotEqual(MediaType.Unknown, artifact.MediaType);
        }
        Assert.Equal((MediaType.Rom, "3ds"), ((await store.FindByPathAsync(library.Id, "roms/nds/Island Trip.3ds", None))!.MediaType,
            (await store.FindByPathAsync(library.Id, "roms/nds/Island Trip.3ds", None))!.Platform));
        Assert.DoesNotContain(await store.ListReviewsAsync(None), item => item.State == ReviewState.Open);
    }

    private sealed record UnknownReview(Guid Id, Guid ArtifactId);

    private static async Task<UnknownReview> UnknownReviewAsync(PostgresStore store, LibraryRoot library, string path)
    {
        var artifact = (await store.FindByPathAsync(library.Id, path, None))!;
        Assert.Equal(MediaType.Unknown, artifact.MediaType);
        var review = (await store.ListReviewsAsync(None)).Single(item => item.Reason == "Unknown content" && item.PayloadJson.Contains(artifact.Id.ToString(), StringComparison.Ordinal));
        return new(review.Id, artifact.Id);
    }

    /// <summary>The synthetic library as the real file system presents it: excluded paths are not enumerated.</summary>
    private sealed class ExcludingLibrary(SyntheticLibrary inner) : IReadOnlyLibraryFileSystem
    {
        public RootVerification Verify(string path) => inner.Verify(path);

        public async IAsyncEnumerable<FileObservation> EnumerateAsync(LibraryRoot root,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var file in inner.EnumerateAsync(root, cancellationToken))
                if (!(root.Exclusions ?? []).Any(pattern => file.RelativePath.StartsWith(pattern[..^2], StringComparison.OrdinalIgnoreCase)))
                    yield return file;
        }

        public ValueTask<Stream> OpenReadAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken) =>
            inner.OpenReadAsync(root, relativePath, cancellationToken);

        public string ResolveContainedPath(LibraryRoot root, string relativePath) => inner.ResolveContainedPath(root, relativePath);
    }

    private static bool ContainersEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal);

    private static async Task<PostgreSqlContainer> StartAsync(string database)
    {
        var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase(database).WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        return postgres;
    }
}
