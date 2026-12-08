using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit.Abstractions;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Unknown-content questions, findings and derived titles on the real database, including the state
/// earlier versions left behind in a production catalog.
/// </summary>
public sealed class DataQualityReconciliationTests(ITestOutputHelper output)
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task SettledQuestionsAndFindingsAreClosedWithProvenanceAndOperatorDecisionsAreKept()
    {
        if (!ContainersEnabled) return;
        await using var postgres = await StartAsync("ludarium_settlement_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var library = await LibraryAsync(store, "Settlement");

        var ignored = await ArtifactAsync(store, library, "PC/Game/redist/a.dat", ArtifactState.Ignored, MediaType.SupportFile);
        var recognised = await ArtifactAsync(store, library, "roms/nes/b.nes", ArtifactState.Present, MediaType.Rom);
        var unknown = await ArtifactAsync(store, library, "PS5/Dump/c.scrambled", ArtifactState.Present, MediaType.Unknown);
        var deferredIgnored = await ArtifactAsync(store, library, "PC/Game/redist/d.dat", ArtifactState.Ignored, MediaType.SupportFile);

        // A legacy random review id, a deterministic one, a still-open question and an operator deferral.
        var legacy = await ReviewAsync(store, Guid.NewGuid(), ignored);
        var deterministic = await ReviewAsync(store, ReviewIdentity.UnknownContent(recognised.Id), recognised);
        var stillOpen = await ReviewAsync(store, ReviewIdentity.UnknownContent(unknown.Id), unknown);
        var duplicate = await ReviewAsync(store, Guid.NewGuid(), unknown);
        var deferred = await ReviewAsync(store, ReviewIdentity.UnknownContent(deferredIgnored.Id), deferredIgnored);
        await store.SetReviewStateAsync(deferred, ReviewState.Deferred, "operator", None);

        foreach (var artifact in new[] { ignored, recognised, unknown })
            await FindingAsync(store, ReviewIdentity.UnknownContentFinding(artifact.Id), artifact.Id);
        await FindingAsync(store, Guid.NewGuid(), unknown.Id); // duplicate of a still-valid finding
        await FindingAsync(store, Guid.NewGuid(), Guid.NewGuid()); // artifact no longer exists

        Assert.Equal(3, await store.ResolveSettledUnknownContentReviewsAsync(library.Id, None));
        Assert.Equal(4, await store.RetireSettledUnknownContentFindingsAsync(library.Id, None));

        var reviews = (await store.ListReviewsAsync(None)).ToDictionary(item => item.Id);
        Assert.Equal((ReviewState.Resolved, ReviewIdentity.SystemIgnored), (reviews[legacy].State, reviews[legacy].Resolution));
        Assert.Equal((ReviewState.Resolved, ReviewIdentity.SystemReclassified), (reviews[deterministic].State, reviews[deterministic].Resolution));
        Assert.Equal((ReviewState.Resolved, ReviewIdentity.SystemSuperseded), (reviews[duplicate].State, reviews[duplicate].Resolution));
        Assert.Equal(ReviewState.Open, reviews[stillOpen].State);
        Assert.Equal(ReviewState.Deferred, reviews[deferred].State);

        var finding = Assert.Single(await store.ListFindingsAsync(None), item => item.Category == HealthRules.UnknownContentCategory);
        Assert.Equal(ReviewIdentity.UnknownContentFinding(unknown.Id), finding.Id);
        Assert.Equal(1, await ScalarAsync(dataSource, "SELECT count(*) FROM audit_events WHERE data->>'action'='FindingsRetiredBySystem'"));
        Assert.Equal(3, await ScalarAsync(dataSource, "SELECT count(*) FROM audit_events WHERE data->>'action'='ReviewResolvedBySystem'"));

        // Idempotent: a second pass finds nothing left to settle.
        Assert.Equal(0, await store.ResolveSettledUnknownContentReviewsAsync(library.Id, None));
        Assert.Equal(0, await store.RetireSettledUnknownContentFindingsAsync(library.Id, None));
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task DumpTagsSceneTagsAndTrademarkSignsDoNotSplitAGame()
    {
        if (!ContainersEnabled) return;
        await using var postgres = await StartAsync("ludarium_title_tags_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var library = await LibraryAsync(store, "Titles");

        foreach (var (path, platform) in new[]
        {
            ("roms/nes/Super Racer (U) (V1.1) [!].nes", "nes"),
            ("roms/snes/Super Racer (E) [b1].sfc", "snes"),
            ("roms/nds/Tower Builder USA NDS-XPA/tower.nds", "nds"),
            ("roms/psvita/Velocity Heroes USA PSV/eboot.bin", "psvita"),
            ("Storm Riders v1 120 000 PS5-PPSA15388/game.pkg", "ps5"),
            ("PC/Crash Racer™/setup.exe", "windows"),
            ("PC/Crash Racer/game.exe", "windows"),
            ("PC/Crash Racer 2/game.exe", "windows"),
            ("roms/gba/Team USA Basketball.gba", "gba"),
        })
            await store.UpsertArtifactAsync(new(Guid.NewGuid(), library.Id, path, 1024, DateTimeOffset.UtcNow, ArtifactState.Present,
                MediaType.Rom, Confidence.Deterministic, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, platform), null, [], None);

        await store.SynchronizeDiscoveredGamesAsync(library.Id, None);
        await store.SynchronizeDiscoveredGamesAsync(library.Id, None);

        var titles = (await store.SearchGamesAsync(new GameQuery { PageSize = 50 }, None)).Items.Select(game => game.Title)
            .Select(LibraryContentPolicy.TitleMatchKey).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["crash racer", "crash racer 2", "storm riders", "super racer", "team usa basketball", "tower builder", "velocity heroes"], titles);
        // The original folder names remain the provenance of the derived titles.
        Assert.True(await ScalarAsync(dataSource, """
            SELECT count(*) FROM metadata_claims, jsonb_array_elements(data->'evidence') e
            WHERE e->>'kind'='directory.raw-title' AND e->>'value' LIKE 'Super Racer (%'
            """) >= 1);
    }

    /// <summary>
    /// The expected effect on the production catalog, on a synthetic library that mirrors its mix:
    /// scene RAR sets, repacked installers with helpers, CUE/BIN tracks, 3DS metadata documents and
    /// PlayStation 5 dump leftovers, with the unknown records, randomly identified reviews, stale
    /// findings and orphaned questions earlier versions left behind.
    /// </summary>
    [Fact]
    [Trait("Category", "Container")]
    public async Task ExpectedEffectOnAProductionShapedCatalog()
    {
        if (!ContainersEnabled) return;
        await using var postgres = await StartAsync("ludarium_effect_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var files = new SyntheticLibrary();
        var library = await LibraryAsync(store, "Games");

        for (var set = 0; set < 25; set++) files.AddRarSet($"PS5/Synthetic.Title.{set:D2}.PS5-DUPLEX", $"duplex-title{set:D2}", 20);
        for (var set = 0; set < 4; set++) files.AddRarSet($"PC/Synthetic.Epic.{set}-RAZOR1911", $"rzr-epic{set}", 30);
        for (var set = 0; set < 6; set++) files.AddRarSet($"roms/psp/Handheld.{set}.USA.PSP-SYNTH", $"hh-{set}", 8);
        files.AddRarSet("PS5/Broken.Title.PS5-DUPLEX", "broken", 10, skip: [4]);
        for (var repack = 0; repack < 12; repack++) files.AddRepack($"PC/Synthetic Repack {repack} [FitGirl Repack]", 10);
        for (var disc = 0; disc < 20; disc++) files.AddCueDisc($"Collections/PS1 Discs/Disc {disc}", $"Disc {disc}");
        for (var title = 0; title < 9; title++)
        {
            files.Add($"roms/3ds/Handheld Title {title}/Handheld Title {title}.cia", $"cia-{title}");
            files.Add($"roms/3ds/Handheld Title {title}/metadata.json", "{}");
        }
        foreach (var leftover in new[] { "eboot.scrambled", "param.dat", "libc.prx", "image.ffpfsc", "app.scrambled", "sce.dat" })
            files.Add($"PS5/Dump Leftovers/{leftover}", leftover);
        files.Add("PC/Synthetic Repack 0 [FitGirl Repack]/redist/old.dat", "redist");

        // The state an earlier version left: files recognised by the old rules keep their type; the rest
        // are Unknown with a randomly identified review and a finding. Already-ignored support files kept
        // an open review; recognised files kept a stale finding.
        var oldRules = new Dictionary<string, MediaType>(StringComparer.OrdinalIgnoreCase)
        {
            [".exe"] = MediaType.WindowsPackage,
            [".cue"] = MediaType.DiscDescriptor,
            [".cia"] = MediaType.Rom
        };
        foreach (var path in files.Paths)
        {
            var nonGame = LibraryContentPolicy.IdentifyNonGamePath(path) is not null;
            var known = oldRules.TryGetValue(Path.GetExtension(path), out var type);
            var artifact = new Artifact(Guid.NewGuid(), library.Id, path, files[path].Length, files.ModifiedAt,
                nonGame ? ArtifactState.Ignored : ArtifactState.Present, nonGame ? MediaType.SupportFile : known ? type : MediaType.Unknown,
                known || nonGame ? Confidence.Medium : Confidence.None, Guid.NewGuid(), files.ModifiedAt, files.ModifiedAt, null,
                ArtifactAnalysis.InferPlatformHint(library.Name, library.Path, path), 1, new string('0', 64));
            await store.UpsertArtifactAsync(artifact, null, [], None);
            if (!known)
                await ReviewAsync(store, Guid.NewGuid(), artifact);
            await FindingAsync(store, ReviewIdentity.UnknownContentFinding(artifact.Id), artifact.Id);
        }

        var before = await CountsAsync(dataSource);
        var coordinator = new ScanCoordinator(store, files, StringComparer.Ordinal);
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "effect");
        var after = await CountsAsync(dataSource);
        await ClassificationReconciliationTests.ScanAsync(store, coordinator, library, "effect-again");
        var again = await CountsAsync(dataSource);

        output.WriteLine($"files: {files.Paths.Count}");
        output.WriteLine($"before: unknown={before.Unknown} openReviews={before.OpenReviews} openUnknownReviews={before.OpenUnknownReviews} unknownFindings={before.UnknownFindings}");
        output.WriteLine($"after:  unknown={after.Unknown} openReviews={after.OpenReviews} openUnknownReviews={after.OpenUnknownReviews} unknownFindings={after.UnknownFindings}");

        // Only the six dump leftovers remain unknown; the broken set asks one question for itself.
        Assert.Equal(6, after.Unknown);
        Assert.Equal(6, after.OpenUnknownReviews);
        Assert.Equal(7, after.OpenReviews);
        Assert.Equal(6, after.UnknownFindings);
        Assert.Equal(after, again);
        Assert.True(before.Unknown > 30 * after.Unknown);
    }

    private sealed record Counts(long Unknown, long OpenReviews, long OpenUnknownReviews, long UnknownFindings);

    private static async Task<Counts> CountsAsync(NpgsqlDataSource dataSource) => new(
        await ScalarAsync(dataSource, $"SELECT count(*) FROM artifacts WHERE data->>'state'='0' AND data->>'mediaType'='{(int)MediaType.Unknown}'"),
        await ScalarAsync(dataSource, "SELECT count(*) FROM review_items WHERE state='Open'"),
        await ScalarAsync(dataSource, "SELECT count(*) FROM review_items WHERE state='Open' AND data->>'reason'='Unknown content'"),
        await ScalarAsync(dataSource, $"SELECT count(*) FROM findings WHERE data->>'category'='{HealthRules.UnknownContentCategory}'"));

    private static bool ContainersEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal);

    private static async Task<PostgreSqlContainer> StartAsync(string database)
    {
        var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase(database).WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        return postgres;
    }

    private static async Task<LibraryRoot> LibraryAsync(PostgresStore store, string name)
    {
        var library = LibraryRoot.Create(name, Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-" + name.ToLowerInvariant())), LibraryKind.Mixed) with
        { IsReadOnly = true, IsAvailable = true };
        await store.UpsertLibraryAsync(library, None);
        return library;
    }

    private static async Task<Artifact> ArtifactAsync(PostgresStore store, LibraryRoot library, string path, ArtifactState state, MediaType type)
    {
        var artifact = new Artifact(Guid.NewGuid(), library.Id, path, 16, DateTimeOffset.UtcNow, state, type, Confidence.Medium, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null);
        await store.UpsertArtifactAsync(artifact, null, [], None);
        return artifact;
    }

    private static async Task<Guid> ReviewAsync(PostgresStore store, Guid id, Artifact artifact)
    {
        await store.AddReviewAsync(new(id, "Unknown content", Severity.Notice, ReviewState.Open,
            System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, artifact.RelativePath }), DateTimeOffset.UtcNow), None);
        return id;
    }

    private static Task FindingAsync(PostgresStore store, Guid id, Guid artifactId) =>
        store.AddFindingAsync(new(id, HealthRules.UnknownContentCategory, Severity.Notice, HealthRules.UnknownContent.Message,
            artifactId, null, DateTimeOffset.UtcNow), None);

    private static async Task<long> ScalarAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(None), System.Globalization.CultureInfo.InvariantCulture);
    }
}
