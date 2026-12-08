using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>The ROM organisation facts read from PostgreSQL (ADR 0101 phase 1). Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.</summary>
public sealed class RomOrganisationPostgresTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task TheStorePagesRomFactsAndThePlanFollowsTheCatalogWithoutWriting()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);

        var library = Guid.NewGuid();
        var otherLibrary = Guid.NewGuid();
        await Execute(dataSource, "INSERT INTO library_roots(id,data,name,path) VALUES($1,'{}'::jsonb,'Games','/library/games')", library);
        await Execute(dataSource, "INSERT INTO library_roots(id,data,name,path) VALUES($1,'{}'::jsonb,'Other','/library/other')", otherLibrary);
        await Artifact(dataSource, otherLibrary, "roms/psx/other.bin", MediaType.DiscImage, Confidence.High, "psx");
        var ff7 = Guid.NewGuid();
        var sheet = Guid.NewGuid();
        var cue = await Artifact(dataSource, library, "roms/psx/ff7.cue", MediaType.DiscDescriptor, Confidence.Medium, "psx");
        var track = await Artifact(dataSource, library, "roms/psx/ff7.bin", MediaType.DiscImage, Confidence.High, "psx");
        var zip = await Artifact(dataSource, library, "roms/snes/pack.zip", MediaType.Archive, Confidence.Medium, "snes");
        await Artifact(dataSource, library, "roms/snes/gone.sfc", MediaType.Rom, Confidence.Medium, "snes", ArtifactState.Missing);
        await Artifact(dataSource, library, "PC/Doom/doom.exe", MediaType.WindowsPackage, Confidence.Deterministic, "windows");
        for (var index = 0; index < 7; index++)
            await Artifact(dataSource, library, $"roms/psx/extra{index}.nfo", MediaType.Unknown, Confidence.None, "psx");
        await Execute(dataSource, "INSERT INTO games(id,title,version,data) VALUES($1,'Final Fantasy VII',1,'{}'::jsonb)", ff7);
        await Execute(dataSource, "INSERT INTO game_artifact_links(game_id,artifact_id,source,created_at) VALUES($1,$2,'scan-grouping',now())", ff7, cue);
        await Execute(dataSource, """
            INSERT INTO bundles(id,data) VALUES($1, jsonb_build_object('id',$1::text,'kind',1,'name','ff7','state',0,
              'members',jsonb_build_array(
                jsonb_build_object('artifactId',$2::text,'role','descriptor','sequence',0,'required',true,'evidence','explicit descriptor'),
                jsonb_build_object('artifactId',$3::text,'role','track','sequence',1,'required',true,'evidence','ff7.bin'))))
            """, sheet, cue, track);
        foreach (var member in new[] { "a.sfc", "b.sfc", "readme/" })
            await Execute(dataSource, "INSERT INTO archive_members(id,artifact_id,path,data) VALUES($1,$2,$3,jsonb_build_object('isDirectory',$4::boolean))",
                Guid.NewGuid(), zip, member, member.EndsWith('/'));

        var counts = await store.CountRomFoldersAsync(None);
        Assert.Equal([("psx", 9), ("snes", 1)], counts.Select(count => (count.Folder, count.Files)));
        Assert.All(counts, count => Assert.Equal(library, count.LibraryId));
        Assert.Empty(await store.ListRomFactsAsync(otherLibrary, ["psx"], null, 10, None));

        // Paging: three facts per page still returns every psx artifact exactly once, in path order.
        var pages = new List<IReadOnlyList<RomFact>>();
        string? after = null;
        do
        {
            pages.Add(await store.ListRomFactsAsync(library, ["psx"], after, 3, None));
            after = pages[^1].Count > 0 ? pages[^1][^1].RelativePath : null;
        } while (pages[^1].Count == 3);
        var psx = pages.SelectMany(page => page).ToArray();
        Assert.Equal(9, psx.Length);
        Assert.All(pages, page => Assert.True(page.Count <= 3));
        var cueFact = Assert.Single(psx, fact => fact.ArtifactId == cue);
        Assert.Equal("Final Fantasy VII", Assert.Single(cueFact.Games).Title);
        Assert.Equal(BundleKind.CueBin, Assert.Single(cueFact.Bundles).Kind);
        Assert.Equal("ff7.bin", Assert.Single(Assert.Single(psx, fact => fact.ArtifactId == track).Bundles).Reference);
        var zipFact = Assert.Single(await store.ListRomFactsAsync(library, ["snes"], null, 10, None));
        Assert.Equal(2, zipFact.ArchiveImages);

        var plan = await new RomOrganisationPlanner(store, pageSize: 4).BuildAsync(null, None);
        Assert.Equal(["roms/psx/Final Fantasy VII/ff7.bin", "roms/psx/Final Fantasy VII/ff7.cue"],
            plan.Moves.Where(move => move.Platform == "psx").Select(move => move.To));
        Assert.Contains(plan.Review, entry => entry.Files.Any(file => file.ArtifactId == zip) && entry.Reason.Contains("several games", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Moves, move => move.From.StartsWith("PC/", StringComparison.Ordinal));

        // The plan is read-only: the catalog is unchanged.
        await using var paths = dataSource.CreateCommand("SELECT relative_path FROM artifacts WHERE id=$1");
        paths.Parameters.AddWithValue(cue);
        Assert.Equal("roms/psx/ff7.cue", await paths.ExecuteScalarAsync());
    }

    private static async Task<Guid> Artifact(NpgsqlDataSource dataSource, Guid library, string path, MediaType mediaType,
        Confidence confidence, string? platform, ArtifactState state = ArtifactState.Present)
    {
        var id = Guid.NewGuid();
        await Execute(dataSource, """
            INSERT INTO artifacts(id,library_id,relative_path,size,data,updated_at)
            VALUES($1,$2,$3,1,jsonb_build_object('id',$1::text,'libraryId',$2::text,'relativePath',$3,'state',$4::int,
              'mediaType',$5::int,'confidence',$6::int,'platform',$7::text),now())
            """, id, library, path, (int)state, (int)mediaType, (int)confidence, (object?)platform ?? DBNull.Value);
        return id;
    }

    private static async Task Execute(NpgsqlDataSource dataSource, string sql, params object[] values)
    {
        await using var command = dataSource.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync();
    }
}
