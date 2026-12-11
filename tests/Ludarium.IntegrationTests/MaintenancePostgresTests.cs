using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The 0.4.21 maintenance queries against PostgreSQL: the hash backlog, retention and the retirement of
/// game-wide covers. Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.
/// </summary>
public sealed class MaintenancePostgresTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>An absolute library path on any platform; the store never touches it.</summary>
    private static string SyntheticRoot(string name) => Path.Combine(Path.GetTempPath(), "ludarium-synthetic", name);

    [Fact]
    [Trait("Category", "Container")]
    public async Task MaintenanceQueriesBehaveAgainstPostgres()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);

        await HashBacklogAsync(store);
        await RetentionAsync(store, dataSource);
        await ArtworkAsync(store, dataSource);
        await ReviewGroupsAsync(store);
        await ScanConvergesAndMergeUndoesAsync(store, dataSource);
    }

    private static async Task ScanConvergesAndMergeUndoesAsync(PostgresStore store, NpgsqlDataSource dataSource)
    {
        // Tag variants of one title become one game on scan.
        var nds = LibraryRoot.Create("Handhelds", SyntheticRoot("handhelds"), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(nds, None);
        foreach (var path in new[] { "roms/nds/Puzzle Party DS [U]/a.nds", "roms/nds/Puzzle Party DS (Europe)/b.nds" })
            await store.UpsertArtifactAsync(new Artifact(Guid.NewGuid(), nds.Id, path, 1, DateTimeOffset.UtcNow, ArtifactState.Present, MediaType.Rom,
                Confidence.High, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "nds"), null, [], None);
        Assert.Equal(1, await store.SynchronizeDiscoveredGamesAsync(nds.Id, None));
        Assert.Equal(1, (await store.ListGamesAsync(None)).Count(game => game.Title == "Puzzle Party DS"));

        // Duplicates as an older scan left them: same title, own links, claims and play state.
        async Task<Guid> LegacyGameAsync(string artifactPath, string platform, bool favorite)
        {
            var id = Guid.NewGuid();
            await using var batch = dataSource.CreateBatch();
            void Command(string sql) { var command = new NpgsqlBatchCommand(sql); command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(platform); batch.BatchCommands.Add(command); }
            Command("INSERT INTO games(id,title,version,data,origin) VALUES($1,'Twin Quest',1,jsonb_build_object('id',$1,'title','Twin Quest','createdAt',now(),'version',1,'origin',0),0)");
            Command("INSERT INTO releases(id,game_id,title,version,data,origin) VALUES(md5('ludarium:release:'||$1::text||':'||$2)::uuid,$1,'Twin Quest',1,jsonb_build_object('id',md5('ludarium:release:'||$1::text||':'||$2)::uuid,'gameId',$1,'title','Twin Quest','platform',$2,'createdAt',now(),'version',1,'origin',0),0)");
            Command("INSERT INTO metadata_claims(id,entity_type,entity_id,field,manual_lock,data,created_at) VALUES(md5('ludarium:claim:title:'||$1::text)::uuid,'Game',$1,'title',false,jsonb_build_object('id',md5('ludarium:claim:title:'||$1::text)::uuid,'entityType','Game','entityId',$1,'field','title','value','Twin Quest' || $2),now())");
            await batch.ExecuteNonQueryAsync();
            await using (var state = dataSource.CreateCommand("INSERT INTO game_user_states(game_id,status,favorite,version,data,updated_at) VALUES($1,0,$2,1,jsonb_build_object('gameId',$1,'favorite',$2),now())"))
            {
                state.Parameters.AddWithValue(id); state.Parameters.AddWithValue(favorite);
                await state.ExecuteNonQueryAsync();
            }
            return id;
        }
        var survivor = await LegacyGameAsync("x", "gb", favorite: false);
        var duplicate = await LegacyGameAsync("y", "gba", favorite: true);
        var groups = await store.ListDuplicateGamesAsync(None);
        var group = Assert.Single(groups, item => item.Title == "Twin Quest");
        Assert.Equal(2, group.Games.Count);

        var preview = await store.PreviewGameMergeAsync(survivor, [duplicate], None);
        Assert.True(preview.Allowed);
        Assert.Contains(preview.Notes, note => note.Contains("play state", StringComparison.Ordinal));
        var versions = new Dictionary<Guid, long> { [survivor] = 1, [duplicate] = 1 };
        await Assert.ThrowsAsync<ConcurrencyException>(() => store.MergeGamesAsync(survivor, [duplicate], new Dictionary<Guid, long> { [survivor] = 1 }, "operator", None));

        async Task<string> StateAsync()
        {
            await using var command = dataSource.CreateCommand("""
                SELECT jsonb_build_object('games',(SELECT jsonb_agg(id ORDER BY id) FROM games WHERE title='Twin Quest'),
                    'releases',(SELECT jsonb_agg(jsonb_build_array(game_id,data->>'platform') ORDER BY data->>'platform') FROM releases WHERE title='Twin Quest'),
                    'states',(SELECT jsonb_agg(jsonb_build_array(game_id,favorite) ORDER BY game_id) FROM game_user_states WHERE game_id = ANY($1)))::text
                """);
            command.Parameters.AddWithValue(new[] { survivor, duplicate });
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var before = await StateAsync();
        var merge = await store.MergeGamesAsync(survivor, [duplicate], versions, "operator", None);
        var games = await store.ListGamesAsync(None);
        Assert.Contains(games, game => game.Id == survivor);
        Assert.DoesNotContain(games, game => game.Id == duplicate);
        var releases = (await store.ListReleasesAsync(survivor, None)).Select(release => release.Platform!).Order().ToArray();
        Assert.Equal(["gb", "gba"], releases);
        Assert.Single(await store.ListGameMergesAsync(10, None));

        await store.UndoGameMergeAsync(merge.Id, "operator", None);
        Assert.Equal(before, await StateAsync());
        Assert.NotNull((await store.ListGameMergesAsync(10, None))[0].UndoneAt);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.UndoGameMergeAsync(merge.Id, "operator", None));

        // A change after the merge blocks its undo.
        var again = await store.MergeGamesAsync(survivor, [duplicate], versions, "operator", None);
        await using (var touch = dataSource.CreateCommand("UPDATE games SET title='Twin Quest Renamed' WHERE id=$1"))
        {
            touch.Parameters.AddWithValue(survivor);
            await touch.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<GameMergeUndoConflictException>(() => store.UndoGameMergeAsync(again.Id, "operator", None));
    }

    private static async Task ReviewGroupsAsync(PostgresStore store)
    {
        var games = LibraryRoot.Create("Groups", SyntheticRoot("groups"), LibraryKind.Mixed);
        var dormant = LibraryRoot.Create("Dormant", SyntheticRoot("dormant"), LibraryKind.Mixed) with { Enabled = false };
        await store.UpsertLibraryAsync(games, None);
        await store.UpsertLibraryAsync(dormant, None);
        async Task<Guid> UnknownAsync(LibraryRoot root, string path, long size)
        {
            var artifact = new Artifact(Guid.NewGuid(), root.Id, path, size, DateTimeOffset.UtcNow, ArtifactState.Present, MediaType.Unknown,
                Confidence.None, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "3ds");
            await store.UpsertArtifactAsync(artifact, null, [], None);
            var review = new ReviewItem(ReviewIdentity.UnknownContent(artifact.Id), "Unknown content", Severity.Notice, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, artifact.RelativePath }), DateTimeOffset.UtcNow);
            await store.AddReviewAsync(review, None);
            return review.Id;
        }
        var leaf = await UnknownAsync(games, "roms/3ds/Leaf/metadata.json", 10);
        var leafExtra = await UnknownAsync(games, "roms/3ds/Leaf/extra/notes.txt", 5);
        await UnknownAsync(games, "roms/3ds/Kart/metadata.json", 7);
        await UnknownAsync(dormant, "Release/file.bin", 99);

        var byTitle = (await store.SearchReviewGroupsAsync(new ReviewGroupQuery { Library = "Groups" }, None)).Items;
        Assert.Equal(["roms/3ds/Kart/*", "roms/3ds/Leaf/*"], byTitle.Select(group => group.PathPattern).Order());
        Assert.Equal(2, byTitle.Single(group => group.PathPattern == "roms/3ds/Leaf/*").Count);
        var byFolder = (await store.SearchReviewGroupsAsync(new ReviewGroupQuery { Library = "Groups", Grouping = ReviewGrouping.Folder }, None)).Items;
        Assert.Contains(byFolder, group => group.PathPattern == "roms/3ds/Leaf/extra/*");

        Assert.DoesNotContain((await store.SearchReviewGroupsAsync(new ReviewGroupQuery(), None)).Items, group => group.Library == "Dormant");
        Assert.Contains((await store.SearchReviewGroupsAsync(new ReviewGroupQuery { IncludeDisabledLibraries = true }, None)).Items, group => group.Library == "Dormant");

        var preview = await store.PreviewReviewGroupAsync([leaf, leafExtra], None);
        Assert.Equal((2, 2, 15L, 0), (preview.Reviews, preview.Artifacts, preview.Bytes, preview.AlreadyResolved));
        Assert.Equal(["Groups"], preview.Libraries);
        Assert.Equal(["roms/3ds/Leaf/extra/notes.txt", "roms/3ds/Leaf/metadata.json"], preview.SamplePaths);
        await Assert.ThrowsAsync<ArgumentException>(() => store.PreviewReviewGroupAsync([], None));

        await store.ApplyReviewGroupActionAsync([leaf, leafExtra], 2, ReviewBulkAction.ClassifySupportContent, null, null, "operator", None);
        var history = await store.ListReviewOperationsAsync(10, None);
        Assert.Equal((2, (DateTimeOffset?)null), (history[0].Reviews, history[0].UndoneAt));
        await store.UndoReviewOperationAsync(history[0].Id, "operator", None);
        Assert.NotNull((await store.ListReviewOperationsAsync(10, None))[0].UndoneAt);
    }

    private static async Task HashBacklogAsync(PostgresStore store)
    {
        var enabled = LibraryRoot.Create("Games", SyntheticRoot("games"), LibraryKind.Mixed);
        var disabled = LibraryRoot.Create("PS5", SyntheticRoot("ps5"), LibraryKind.Mixed) with { Enabled = false };
        await store.UpsertLibraryAsync(enabled, None);
        await store.UpsertLibraryAsync(disabled, None);
        Artifact Present(LibraryRoot root, string path, long size, ArtifactState state = ArtifactState.Present) =>
            new(Guid.NewGuid(), root.Id, path, size, DateTimeOffset.UtcNow, state, MediaType.Rom, Confidence.High, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "gb");
        var first = Present(enabled, "roms/gb/a.gb", 10);
        var second = Present(enabled, "roms/gb/b.gb", 20);
        await store.UpsertArtifactAsync(first, null, [], None);
        await store.UpsertArtifactAsync(second, null, [], None);
        await store.UpsertArtifactAsync(Present(enabled, "roms/gb/gone.gb", 5, ArtifactState.Missing), null, [], None);
        await store.UpsertArtifactAsync(Present(disabled, "x.gb", 7), null, [], None);

        Assert.Equal((2L, 30L), await store.CountUnhashedArtifactsAsync(None));
        var page = await store.ListUnhashedArtifactsAsync(Guid.Empty, 1, None);
        var rest = await store.ListUnhashedArtifactsAsync(page[0].Id, 10, None);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), page.Concat(rest).Select(item => item.Id).Order());

        var content = new ContentBlob(Guid.NewGuid(), 10, new string('a', 64), null, null, DateTimeOffset.UtcNow);
        await store.UpsertArtifactAsync(first with { Sha256 = content.Sha256, ContentBlobId = content.Id, Version = 2 }, content, [], None);
        Assert.Equal((1L, 20L), await store.CountUnhashedArtifactsAsync(None));

        var empty = LibraryRoot.Create("Empty", SyntheticRoot("empty"), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(empty, None);
        var coverage = (await store.ListLibraryHealthAsync(None)).ToDictionary(item => item.LibraryId);
        Assert.Equal((2L, 1L, 20L), (coverage[enabled.Id].Artifacts, coverage[enabled.Id].HashedArtifacts, coverage[enabled.Id].UnhashedBytes));
        Assert.Equal((1L, 0L, 7L), (coverage[disabled.Id].Artifacts, coverage[disabled.Id].HashedArtifacts, coverage[disabled.Id].UnhashedBytes));
        Assert.Equal((0L, 0L, 0L), (coverage[empty.Id].Artifacts, coverage[empty.Id].HashedArtifacts, coverage[empty.Id].UnhashedBytes));
        Assert.Null(coverage[enabled.Id].LastIntegrityScan);
        var integrity = await store.CreateScanAsync(enabled.Id, ScanMode.Integrity, null, None);
        var checkedAt = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        await store.UpdateScanAsync(integrity with { State = ScanState.Completed, FinishedAt = checkedAt }, None);
        var failed = await store.CreateScanAsync(enabled.Id, ScanMode.Integrity, null, None);
        await store.UpdateScanAsync(failed with { State = ScanState.Failed, FinishedAt = checkedAt.AddHours(1) }, None);
        Assert.Equal(checkedAt, (await store.ListLibraryHealthAsync(None)).Single(item => item.LibraryId == enabled.Id).LastIntegrityScan);
        Assert.Null((await store.GetArtifactDetailsAsync(second.Id, None))!.ContentBlob);

        var secondObservation = content with { Id = Guid.NewGuid(), VerifiedAt = content.VerifiedAt.AddDays(1), Crc32 = "abcdef01" };
        var copy = Present(disabled, "copy.gb", first.Size) with { Sha256 = content.Sha256 };
        await store.UpsertArtifactAsync(copy, secondObservation, [], None);
        var shared = Assert.IsType<ContentBlob>((await store.GetArtifactDetailsAsync(first.Id, None))!.ContentBlob);
        Assert.Equal(content.Id, shared.Id);
        Assert.Equal(secondObservation.Crc32, shared.Crc32);
        Assert.Equal(secondObservation.VerifiedAt.ToUnixTimeMilliseconds(), shared.VerifiedAt.ToUnixTimeMilliseconds());
    }

    private static async Task RetentionAsync(PostgresStore store, NpgsqlDataSource dataSource)
    {
        var old = DateTimeOffset.UtcNow.AddDays(-400);
        ReviewItem Resolved(string resolution) => new(Guid.NewGuid(), "Unknown content", Severity.Notice, ReviewState.Resolved, "{}", old, old, resolution);
        var system = Resolved(ReviewIdentity.SystemReclassified);
        var operatorDecision = Resolved("Keep: homebrew");
        await store.AddReviewAsync(system, None);
        await store.AddReviewAsync(operatorDecision, None);
        async Task AuditAsync(string action)
        {
            await using var command = dataSource.CreateCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2::jsonb,$3)");
            var id = Guid.NewGuid();
            command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue($$"""{"id":"{{id}}","actor":"test","action":"{{action}}","targetType":"Game","targetId":"{{Guid.Empty}}","correlationId":"{{Guid.Empty}}","createdAt":"{{old:O}}"}""");
            command.Parameters.AddWithValue(old);
            await command.ExecuteNonQueryAsync();
        }
        await AuditAsync("GameUpdated");
        await AuditAsync("GameCreated");

        var result = await store.ApplyRetentionAsync(DateTimeOffset.UtcNow.AddDays(-180), DateTimeOffset.UtcNow.AddDays(-365), None);

        Assert.True(result.Reviews >= 1);
        Assert.True(result.AuditEvents >= 1);
        var ids = (await store.ListReviewsAsync(None)).Select(item => item.Id).ToHashSet();
        Assert.DoesNotContain(system.Id, ids);
        Assert.Contains(operatorDecision.Id, ids);
        await using var actions = dataSource.CreateCommand("SELECT array_agg(data->>'action') FROM audit_events");
        var remaining = Assert.IsType<string[]>(await actions.ExecuteScalarAsync());
        Assert.Contains("GameCreated", remaining);
        Assert.DoesNotContain("GameUpdated", remaining);
        Assert.Contains("RetentionApplied", remaining);
    }

    private static async Task ArtworkAsync(PostgresStore store, NpgsqlDataSource dataSource)
    {
        var game = await store.CreateGameAsync("Synthetic Racer", "tester", None);
        var bare = await store.CreateGameAsync("Synthetic Golf", "tester", None);
        GameArtwork Cover(Guid gameId, string? platform, string source = "Provider", ArtworkVerificationStatus status = ArtworkVerificationStatus.Unverified, decimal quality = 50) =>
            new(Guid.NewGuid(), gameId, ArtworkRole.BoxFront, status, source, "synthetic", null, "title", Confidence.Medium,
                600, 800, 0.75m, 1000, new string('c', 64), quality, DateTimeOffset.UtcNow, true, platform);
        var legacy = Cover(game.Id, null);
        var platformCover = Cover(game.Id, "gb", quality: 90);
        var onlyLegacy = Cover(bare.Id, null);
        foreach (var cover in new[] { legacy, platformCover, onlyLegacy }) await store.UpsertGameArtworkAsync(cover, None);

        Assert.Equal(legacy.Id, (await store.GetSelectedGameArtworkAsync(game.Id, None))?.Id);
        Assert.Equal(1, await store.RetireLegacyArtworkSelectionsAsync(None));
        Assert.Equal(0, await store.RetireLegacyArtworkSelectionsAsync(None));

        // A game-wide request now gets the platform cover; a game without one keeps its old cover.
        Assert.Equal(platformCover.Id, (await store.GetSelectedGameArtworkAsync(game.Id, None))?.Id);
        Assert.Equal(platformCover.Id, (await store.GetSelectedGameArtworkAsync(game.Id, None, "gb"))?.Id);
        Assert.Null(await store.GetSelectedGameArtworkAsync(game.Id, None, "gba"));
        Assert.Equal(onlyLegacy.Id, (await store.GetSelectedGameArtworkAsync(bare.Id, None))?.Id);
        Assert.False((await store.ListGameArtworkAsync(game.Id, None)).Single(item => item.Id == legacy.Id).Selected);
        await using var audit = dataSource.CreateCommand("SELECT count(*) FROM audit_events WHERE data->>'action'='ArtworkRetiredBySystem'");
        Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
    }
}
