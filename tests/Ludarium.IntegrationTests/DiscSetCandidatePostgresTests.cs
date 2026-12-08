using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Which file a disc game plays, as the store sees it: a scan links one file per game folder, so the
/// sheet beside a linked track has to be found. Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.
/// </summary>
public sealed class DiscSetCandidatePostgresTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);
    private static readonly string HashC = new('c', 64);

    [Fact]
    [Trait("Category", "Container")]
    public async Task ATrackFindsItsSheetAndNeverAWrongOne()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var library = LibraryRoot.Create("Discs", Path.Combine(Path.GetTempPath(), "ludarium-synthetic", "discs"), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(library, None);

        async Task<Artifact> FileAsync(string path, MediaType media, string platform, string? hash)
        {
            var artifact = new Artifact(Guid.NewGuid(), library.Id, path, 100, DateTimeOffset.UtcNow, ArtifactState.Present, media,
                Confidence.High, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, platform, Sha256: hash);
            var content = hash is null ? null : new ContentBlob(Guid.NewGuid(), 100, hash, null, null, DateTimeOffset.UtcNow);
            await store.UpsertArtifactAsync(artifact, content, [], None);
            return artifact;
        }
        // The names sort the track first in any collation, which is what makes a scan link only the track.
        await FileAsync("roms/PS1/Solo Game/A.bin", MediaType.DiscImage, "psx", HashA);
        var soloSheet = await FileAsync("roms/PS1/Solo Game/Z.cue", MediaType.DiscDescriptor, "psx", HashB);
        await FileAsync("roms/PS1/Two Discs/A.bin", MediaType.DiscImage, "psx", HashA);
        await FileAsync("roms/PS1/Two Discs/Disc 1.cue", MediaType.DiscDescriptor, "psx", HashB);
        await FileAsync("roms/PS1/Two Discs/Disc 2.cue", MediaType.DiscDescriptor, "psx", HashC);
        var ps2Track = await FileAsync("roms/PS2/Other Game/A.bin", MediaType.DiscImage, "ps2", HashA);
        await FileAsync("roms/PS2/Other Game/Z.cue", MediaType.DiscDescriptor, "ps2", HashB);
        var chd = await FileAsync("roms/PS1/Compressed/A.chd", MediaType.DiscImage, "psx", HashA);
        await FileAsync("roms/PS1/Compressed/Z.cue", MediaType.DiscDescriptor, "psx", HashB);
        await store.SynchronizeDiscoveredGamesAsync(library.Id, None);

        async Task<Game> GameAsync(string title) => Assert.Single(await store.ListGamesAsync(None), game => game.Title == title);
        async Task<BrowserPlayCandidate?> CandidateAsync(string title) =>
            await store.GetBrowserPlayCandidateAsync((await GameAsync(title)).Id, None);

        Assert.Equal(soloSheet.Id, (await CandidateAsync("Solo Game"))?.ArtifactId);
        // Two different sheets beside one track are a choice Ludarium does not make.
        Assert.Null(await CandidateAsync("Two Discs"));
        // A platform that does not play sheets, and a file that is no track, keep what was linked.
        Assert.Equal(ps2Track.Id, (await CandidateAsync("Other Game"))?.ArtifactId);
        Assert.Equal(chd.Id, (await CandidateAsync("Compressed"))?.ArtifactId);

        // The playable filter and the summary must agree with the player about the track-only game.
        var playable = await store.SearchGamesAsync(new GameQuery { PlayableOnly = true, Page = 1, PageSize = 25 }, None);
        Assert.Contains(playable.Items, game => game.Title == "Solo Game");

        // Two copies of one disc in two folders: equal hashes make them one disc, unequal ones do not.
        var copyGame = await store.CreateGameAsync("Copied Game", "integration-test", None);
        async Task LinkAsync(Artifact artifact)
        {
            await using var link = dataSource.CreateCommand(
                "INSERT INTO game_artifact_links(game_id,artifact_id,source,created_at) VALUES($1,$2,'integration-test',now())");
            link.Parameters.AddWithValue(copyGame.Id);
            link.Parameters.AddWithValue(artifact.Id);
            await link.ExecuteNonQueryAsync();
        }
        await LinkAsync(await FileAsync("roms/PS1/Copy Two/A.bin", MediaType.DiscImage, "psx", HashA));
        await FileAsync("roms/PS1/Copy Two/Z.cue", MediaType.DiscDescriptor, "psx", HashB);
        await LinkAsync(await FileAsync("roms/PS1/Copy One/A.bin", MediaType.DiscImage, "psx", HashA));
        var firstCopy = await FileAsync("roms/PS1/Copy One/Z.cue", MediaType.DiscDescriptor, "psx", HashB);
        Assert.Equal(firstCopy.Id, (await store.GetBrowserPlayCandidateAsync(copyGame.Id, None))?.ArtifactId);

        await LinkAsync(await FileAsync("roms/PS1/Copy Three/A.bin", MediaType.DiscImage, "psx", HashC));
        await FileAsync("roms/PS1/Copy Three/Z.cue", MediaType.DiscDescriptor, "psx", HashB);
        Assert.Null(await store.GetBrowserPlayCandidateAsync(copyGame.Id, None));
    }
}
