using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>What the counters and open questions say after a scan. Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.</summary>
public sealed class OpenQuestionCountersPostgresTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task ABundledFileIsNotUnidentifiedAndAnOpenQuestionStaysCurrent()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        var library = LibraryRoot.Create("Consoles", Path.Combine(Path.GetTempPath(), "ludarium-synthetic", "consoles"), LibraryKind.Mixed);
        await store.UpsertLibraryAsync(library, None);

        async Task<Artifact> UnknownAsync(string path)
        {
            var artifact = new Artifact(Guid.NewGuid(), library.Id, path, 1, DateTimeOffset.UtcNow, ArtifactState.Present, MediaType.Unknown,
                Confidence.None, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "ps5");
            await store.UpsertArtifactAsync(artifact, null, [], None);
            return artifact;
        }
        var executable = await UnknownAsync("Title/eboot.bin");
        var level = await UnknownAsync("Title/Media/level1");
        await UnknownAsync("Elsewhere/loose.dat");

        Assert.Equal(3, (await store.GetHealthSummaryAsync(None)).Unknown);
        var bundle = new Bundle(Guid.NewGuid(), BundleKind.ExtractedTitle, "Title", BundleState.Unverified,
            [new(executable.Id, "executable", 0, true, "eboot.bin beside sce_sys"), new(level.Id, "title data", 1, false, "file in the title folder")], []);
        await store.AddBundleAsync(bundle, None);

        // Only the file no question covers still counts, in both places that report it.
        Assert.Equal(1, (await store.GetHealthSummaryAsync(None)).Unknown);
        Assert.Equal(1, (await store.GetDashboardSummaryAsync(None)).UnknownArtifacts);

        // A later scan that finds more files updates the open question, and raises no second one.
        var id = Guid.NewGuid();
        await store.AddReviewAsync(new(id, "Extracted console title", Severity.Notice, ReviewState.Open, "{\"files\":2}", DateTimeOffset.UtcNow), None);
        await store.AddReviewAsync(new(id, "Extracted console title", Severity.Notice, ReviewState.Open, "{\"files\":800}", DateTimeOffset.UtcNow), None);
        var review = Assert.Single(await store.ListReviewsAsync(None), item => item.Id == id);
        Assert.Equal("{\"files\":800}", review.PayloadJson);

        // An operator's answer stays as it was given.
        await using (var resolve = dataSource.CreateCommand(
            "UPDATE review_items SET state='Resolved',data=jsonb_set(jsonb_set(data,'{state}',to_jsonb(2)),'{resolution}','\"Keep it\"'::jsonb) WHERE id=$1"))
        {
            resolve.Parameters.AddWithValue(id);
            await resolve.ExecuteNonQueryAsync();
        }
        await store.AddReviewAsync(new(id, "Extracted console title", Severity.Notice, ReviewState.Open, "{\"files\":900}", DateTimeOffset.UtcNow), None);
        review = Assert.Single(await store.ListReviewsAsync(None), item => item.Id == id);
        Assert.Equal(ReviewState.Resolved, review.State);
        Assert.Equal("{\"files\":800}", review.PayloadJson);
    }
}
