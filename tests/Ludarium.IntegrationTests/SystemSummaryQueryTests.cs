using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The dashboard, storage and metrics summaries were rewritten as single-pass aggregates. These tests
/// seed one small library covering every counter and compare each field with the original queries.
/// </summary>
public sealed class SystemSummaryQueryTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task SinglePassSummariesMatchTheOriginalQueriesFieldByField()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;

        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_summary_test")
            .WithUsername("ludarium")
            .WithPassword("synthetic-test-password")
            .Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);

        var library = LibraryRoot.Create("Synthetic", Path.GetFullPath(Path.Combine(Path.GetTempPath(),
            "ludarium-summary-library")), LibraryKind.Mixed) with
        { IsReadOnly = true, IsAvailable = true, HasEntries = true };
        var unavailable = LibraryRoot.Create("Unavailable", Path.GetFullPath(Path.Combine(Path.GetTempPath(),
            "ludarium-summary-unavailable")), LibraryKind.Mixed) with
        { IsReadOnly = true, IsAvailable = false };
        await store.UpsertLibraryAsync(library, None);
        await store.UpsertLibraryAsync(unavailable, None);

        var shared = Content(100, 'a');
        var first = await AddArtifactAsync(store, library, "nes/First.nes", 100, ArtifactState.Present, MediaType.Rom, shared);
        var copy = await AddArtifactAsync(store, library, "nes/copy/First.nes", 100, ArtifactState.Present, MediaType.Rom, shared);
        await AddArtifactAsync(store, library, "nes/again/First.nes", 100, ArtifactState.Present, MediaType.Rom, shared);
        var unknown = await AddArtifactAsync(store, library, "misc/readme.bin", 50, ArtifactState.Present, MediaType.Unknown, null);
        await AddArtifactAsync(store, library, "nes/Gone.nes", 70, ArtifactState.Missing, MediaType.Rom, Content(70, 'b'));
        await AddArtifactAsync(store, library, "psx/Disc.bin", 300, ArtifactState.Present, MediaType.DiscImage, Content(300, 'c'));

        var alpha = await store.CreateGameAsync("Alpha", "integration-test", None);
        var alphaCase = await store.CreateGameAsync("alpha", "integration-test", None);
        var beta = await store.CreateGameAsync("Beta", "integration-test", None);
        var steam = await store.CreateGameAsync("Steam", "integration-test", None);
        await store.CreateReleaseAsync(alpha.Id, "Alpha", "nes", null, null, "integration-test", None);
        await store.CreateReleaseAsync(alphaCase.Id, "alpha", "nes", null, null, "integration-test", None);
        await store.CreateReleaseAsync(beta.Id, "Beta", "snes", null, null, "integration-test", None);
        await store.CreateReleaseAsync(steam.Id, "Steam", "pc", null, null, "integration-test", None);

        await store.AddBundleAsync(new Bundle(Guid.NewGuid(), BundleKind.SingleRom, "First", BundleState.Complete,
            [new BundleMember(first.Id, "rom", 0, true, "fixture")], []), None);
        await store.AddFindingAsync(new Finding(Guid.NewGuid(), "integrity", Severity.Critical, "fixture", first.Id, null, DateTimeOffset.UtcNow), None);
        await store.AddFindingAsync(new Finding(Guid.NewGuid(), "integrity", Severity.Warning, "fixture", first.Id, null, DateTimeOffset.UtcNow), None);
        await store.AddReviewAsync(Review("Unknown content", Severity.Notice, ReviewState.Open, unknown.Id), None);
        await store.AddReviewAsync(Review("Possible duplicate", Severity.Warning, ReviewState.Open, copy.Id), None);
        await store.AddReviewAsync(Review("Integrity changed", Severity.Critical, ReviewState.Open, first.Id), None);
        await store.AddReviewAsync(Review("Possible duplicate", Severity.Warning, ReviewState.Resolved, first.Id), None);
        await store.UpsertGameArtworkAsync(Artwork(alpha.Id, 55.25m, ArtworkVerificationStatus.Unverified), None);
        await store.UpsertGameArtworkAsync(Artwork(beta.Id, 90m, ArtworkVerificationStatus.NeedsReview), None);
        await store.UpsertGameArtworkAsync(Artwork(alphaCase.Id, 95m, ArtworkVerificationStatus.AutomaticallyVerified), None);
        await ExecuteAsync(dataSource, """
            INSERT INTO catalog_sources(id,name,format,version,data) VALUES(gen_random_uuid(),'fixture','logiqx','1','{}');
            INSERT INTO match_candidates(id,artifact_id,catalog_entry_id,state,data,created_at)
            VALUES(gen_random_uuid(),gen_random_uuid(),gen_random_uuid(),'Proposed','{}',now()),
                  (gen_random_uuid(),gen_random_uuid(),gen_random_uuid(),'Accepted','{}',now());
            """);

        // A catalog import before any completed scan is its own dashboard state; compare it first.
        await AssertDashboardMatchesOriginalAsync(store, dataSource);
        Assert.True((await store.GetDashboardSummaryAsync(None)).CatalogImportedWithoutScan);

        var started = DateTimeOffset.UtcNow.AddMinutes(-10);
        var deep = await AddScanAsync(store, library, ScanMode.Deep, ScanState.Completed, 600, started, started.AddSeconds(60));
        await AddScanAsync(store, library, ScanMode.Quick, ScanState.Completed, 45, started, started.AddSeconds(9));
        await AddScanAsync(store, library, ScanMode.Quick, ScanState.Failed, 3, started, null);
        var processing = await AddScanAsync(store, library, ScanMode.Quick, ScanState.Processing, 10, started, null);
        await AddScanAsync(store, library, ScanMode.Quick, ScanState.Paused, 0, null, null);
        var queued = await AddScanAsync(store, library, ScanMode.Deep, ScanState.Queued, 0, null, null);

        var queuedJob = await store.EnqueueJobAsync("ArtworkEnrichment", "{}", null, None);
        var leasedJob = await store.EnqueueJobAsync("MetadataEnrichment", "{}", null, None);
        var deadJob = await store.EnqueueJobAsync("Unknown", "{}", null, None);
        await store.UpdateJobAsync(leasedJob with { State = JobState.Leased }, None);
        await store.UpdateJobAsync(deadJob with { State = JobState.DeadLetter }, None);
        Assert.NotNull(queuedJob);

        var dashboard = await AssertDashboardMatchesOriginalAsync(store, dataSource);
        Assert.Equal(2, dashboard.Libraries);
        Assert.Equal(6, dashboard.Artifacts);
        Assert.Equal(5, dashboard.PresentArtifacts);
        Assert.Equal(2, dashboard.Games);
        Assert.Equal(2, dashboard.Releases);
        Assert.Equal(1, dashboard.ExcludedSupportGames);
        Assert.Equal(650, dashboard.TotalBytes);
        Assert.Equal(4, dashboard.HashedArtifacts);
        Assert.Equal(4, dashboard.RecognizedArtifacts);
        Assert.Equal(1, dashboard.UnknownArtifacts);
        Assert.Equal(1, dashboard.MissingArtifacts);
        Assert.Equal(2, dashboard.DuplicateArtifacts);
        Assert.Equal(200, dashboard.DuplicateBytes);
        Assert.Equal(2, dashboard.OpenReviews);
        Assert.Equal(3, dashboard.OpenReviewRecords);
        Assert.Equal(1, dashboard.CriticalFindings);
        Assert.Equal(3, dashboard.ActiveScans);
        Assert.Equal(1, dashboard.RootsRequiringAttention);
        Assert.Equal(1, dashboard.UnresolvedGameCandidates);
        Assert.Equal(2, dashboard.ArtworkNeedingReview);
        Assert.False(dashboard.CatalogImportedWithoutScan);
        Assert.NotNull(dashboard.LastFullScanAt);
        Assert.NotNull(dashboard.LastIncrementalScanAt);

        var storage = await store.GetStorageSummaryAsync(None);
        Assert.Equal(dashboard.TotalBytes, storage.TotalBytes);
        Assert.Equal(dashboard.DuplicateBytes, storage.DuplicateBytes);

        // The metrics aggregate must report exactly what counting the loaded lists reported.
        Assert.Equal(await ListBasedMetricsAsync(store), await store.GetSystemMetricsCountsAsync(None));
        var metrics = await store.GetSystemMetricsCountsAsync(None);
        Assert.Equal((1, 1, 1, 3), (metrics.QueuedJobs, metrics.ActiveJobs, metrics.FailedJobs, metrics.TotalJobs));
        Assert.Equal((1, 1), (metrics.ActiveScans, metrics.FailedScans));
        Assert.Equal(7.5, metrics.AverageScanItemsPerSecond);
        Assert.Equal(2, metrics.ArtworkNeedingReview);
        // (55.25 + 90) / 2 = 72.625, rounded half-to-even exactly as Math.Round did over the list.
        Assert.Equal(72.62m, metrics.AverageArtworkQuality);

        // The worker resumes the oldest runnable scan first and skips paused and finished ones.
        Assert.Equal(processing.Id, (await store.GetNextRunnableScanAsync(None))?.Id);
        await store.UpdateScanAsync(processing with { State = ScanState.Completed, FinishedAt = DateTimeOffset.UtcNow }, None);
        Assert.Equal(queued.Id, (await store.GetNextRunnableScanAsync(None))?.Id);
        await store.UpdateScanAsync(queued with { State = ScanState.Cancelling }, None);
        Assert.Equal(queued.Id, (await store.GetNextRunnableScanAsync(None))?.Id);
        await store.UpdateScanAsync(queued with { State = ScanState.Cancelled }, None);
        Assert.Null(await store.GetNextRunnableScanAsync(None));
        Assert.NotEqual(Guid.Empty, deep.Id);

        // Artifact details resolve through the schema 28 indexes and still return the same rows.
        var details = await store.GetArtifactDetailsAsync(first.Id, None);
        Assert.NotNull(details);
        Assert.Single(details.Bundles);
        Assert.Equal(2, details.Findings.Count);
        Assert.Single(details.Evidence);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task SchemaTwentyEightAddsLookupIndexesAndStopsRerunningTheStartupDedupes()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;

        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_schema_test")
            .WithUsername("ludarium")
            .WithPassword("synthetic-test-password")
            .Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);
        Assert.Equal(PostgresStore.CurrentSchemaVersion, await store.GetSchemaVersionAsync(None));

        await using (var indexes = dataSource.CreateCommand("""
            SELECT count(*) FROM pg_indexes WHERE schemaname='public' AND indexname IN
              ('ix_artifact_evidence_artifact','ix_archive_members_artifact','ix_findings_artifact',
               'ix_bundles_members','ix_scan_runs_runnable')
            """))
            Assert.Equal(5L, await indexes.ExecuteScalarAsync());

        // Migration 3 removed duplicate evidence once. Before the guard it rescanned the whole table on
        // every start; a row it would have deleted now survives a restart, proving it no longer runs.
        var artifactId = Guid.NewGuid();
        await ExecuteAsync(dataSource, $$"""
            INSERT INTO artifact_evidence(artifact_id,data) VALUES
              ('{{artifactId}}','{"kind":"k","value":"v","source":"s","sourceVersion":"1"}'),
              ('{{artifactId}}','{"kind":"k","value":"v","source":"s","sourceVersion":"1"}');
            """);
        await store.InitializeAsync(None);
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM artifact_evidence WHERE artifact_id=$1");
        count.Parameters.AddWithValue(artifactId);
        Assert.Equal(2L, await count.ExecuteScalarAsync());
        Assert.Equal(PostgresStore.CurrentSchemaVersion, await store.GetSchemaVersionAsync(None));
    }

    private static async Task<DashboardSummary> AssertDashboardMatchesOriginalAsync(PostgresStore store, NpgsqlDataSource dataSource)
    {
        var expected = await OriginalDashboardAsync(dataSource);
        var actual = await store.GetDashboardSummaryAsync(None);
        Assert.Equal(expected, actual);
        return actual;
    }

    /// <summary>The dashboard query as it stood at schema 27: one scalar subquery per counter.</summary>
    private static async Task<DashboardSummary> OriginalDashboardAsync(NpgsqlDataSource dataSource)
    {
        var visible = CatalogVisibility.SqlPredicate("g");
        var sql = $$$"""
        SELECT
          (SELECT count(*) FROM library_roots), (SELECT count(*) FROM artifacts),
          (SELECT count(*) FROM artifacts WHERE data->>'state'='0'),
          (SELECT count(DISTINCT lower(g.title)) FROM games g WHERE {{{visible}}}),
          (SELECT count(DISTINCT lower(g.data->>'title') || ':' || coalesce(r.data->>'platform',''))
             FROM releases r JOIN games g ON g.id=(r.data->>'gameId')::uuid WHERE {{{visible}}}),
          (SELECT count(*) FROM bundles),
          (SELECT coalesce(sum(size),0) FROM artifacts WHERE data->>'state'='0'),
          (SELECT count(*) FROM artifacts WHERE data->>'state'='0' AND sha256 IS NOT NULL),
          (SELECT count(*) FROM artifacts WHERE data->>'state'='0' AND data->>'mediaType'<>'7'),
          (SELECT count(*) FROM artifacts WHERE data->>'state'='0' AND data->>'mediaType'='7'),
          (SELECT count(*) FROM artifacts WHERE data->>'state'='1'),
          (SELECT coalesce(sum(c-1),0) FROM (SELECT count(*) c FROM artifacts WHERE sha256 IS NOT NULL AND data->>'state'='0' GROUP BY size,sha256 HAVING count(*)>1) d),
          (SELECT coalesce(sum((c-1)*size),0) FROM (SELECT size,count(*) c FROM artifacts WHERE sha256 IS NOT NULL AND data->>'state'='0' GROUP BY size,sha256 HAVING count(*)>1) d),
          (SELECT count(*) FROM review_items WHERE state='Open' AND data->>'reason'<>'Unknown content'),
          (SELECT count(*) FROM findings WHERE data->>'severity'='3'),
          (SELECT count(*) FROM scan_runs WHERE data->>'state' NOT IN ('6','7','8')),
          (SELECT count(*) FROM library_roots l WHERE coalesce((l.data->>'enabled')::boolean,true)=true AND
             (coalesce((l.data->>'isAvailable')::boolean,false)=false OR coalesce((l.data->>'isReadOnly')::boolean,false)=false OR
              (coalesce((l.data->>'hasEntries')::boolean,true)=false AND EXISTS (SELECT 1 FROM artifacts a WHERE a.library_id=l.id AND a.data->>'state'='0')))),
          (SELECT count(DISTINCT lower(g.title)) FROM games g WHERE NOT ({{{visible}}})),
          (SELECT count(*) FROM match_candidates WHERE state NOT IN ('Accepted','Rejected')),
          (SELECT max((data->>'finishedAt')::timestamptz) FROM scan_runs WHERE data->>'state'='6' AND data->>'mode' IN ('1','2')),
          (SELECT max((data->>'finishedAt')::timestamptz) FROM scan_runs WHERE data->>'state'='6' AND data->>'mode'='0'),
          ((SELECT count(*) FROM catalog_sources) > 0 AND (SELECT count(*) FROM scan_runs WHERE data->>'state'='6') = 0),
          (SELECT count(*) FROM review_items WHERE state='Open'),
          (SELECT count(*) FROM (
             SELECT DISTINCT game_id,coalesce(data->>'platform','')
             FROM game_artwork
             WHERE quality_score<80 OR data->>'verificationStatus' IN ('0','3')
           ) artwork_review)
        """;
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(None); await reader.ReadAsync(None);
        return new(reader.GetInt64(0),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10),
            reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14), reader.GetInt64(15), reader.GetInt64(16),
            reader.GetInt64(17), reader.GetInt64(18), reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20), reader.GetBoolean(21),
            reader.GetInt64(22), reader.GetInt64(23));
    }

    /// <summary>The counting the metrics endpoint did before schema 28, over the loaded lists.</summary>
    private static async Task<SystemMetricsCounts> ListBasedMetricsAsync(PostgresStore store)
    {
        var jobs = await store.ListJobsAsync(None);
        var scans = await store.ListScansAsync(None);
        var reviews = await store.ListReviewGroupsAsync(ReviewState.Open, None);
        var artwork = await store.ListArtworkNeedingReviewAsync(None);
        var completedScans = scans.Where(scan => scan.State == ScanState.Completed && scan.StartedAt is not null && scan.FinishedAt is not null).ToArray();
        return new(jobs.Count(job => job.State == JobState.Queued), jobs.Count(job => job.State == JobState.Leased),
            jobs.Count(job => job.State is JobState.Failed or JobState.DeadLetter), jobs.Count,
            scans.Count(scan => scan.State is ScanState.Discovering or ScanState.Processing or ScanState.Verifying),
            scans.Count(scan => scan.State == ScanState.Failed),
            completedScans.Length == 0 ? 0 : Math.Round(completedScans.Average(scan => scan.ItemsCompleted / Math.Max(1, (scan.FinishedAt!.Value - scan.StartedAt!.Value).TotalSeconds)), 2),
            reviews.Count, reviews.Sum(group => group.Count), reviews.Sum(group => group.EstimatedBytes),
            artwork.Count, artwork.Count == 0 ? 100 : Math.Round(artwork.Average(item => item.QualityScore), 2));
    }

    private static ContentBlob Content(long size, char hash) =>
        new(Guid.NewGuid(), size, new string(hash, 64), new string(hash, 40), new string(hash, 8), DateTimeOffset.UtcNow);

    private static async Task<Artifact> AddArtifactAsync(PostgresStore store, LibraryRoot library, string path, long size,
        ArtifactState state, MediaType mediaType, ContentBlob? content)
    {
        var artifact = new Artifact(Guid.NewGuid(), library.Id, path, size, DateTimeOffset.UtcNow, state, mediaType,
            Confidence.High, content?.Id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "nes", Sha256: content?.Sha256);
        var evidence = new Evidence("signature", path, "fixture", "1", Confidence.High, DateTimeOffset.UtcNow);
        await store.UpsertArtifactAsync(artifact, content, [evidence], None);
        // A rescan presents the same evidence again; the indexed NOT EXISTS keeps it single.
        await store.UpsertArtifactAsync(artifact, content, [evidence], None);
        return artifact;
    }

    private static async Task<ScanRun> AddScanAsync(PostgresStore store, LibraryRoot library, ScanMode mode, ScanState state,
        long items, DateTimeOffset? startedAt, DateTimeOffset? finishedAt)
    {
        var scan = await store.CreateScanAsync(library.Id, mode, null, None);
        var updated = scan with { State = state, ItemsCompleted = items, StartedAt = startedAt, FinishedAt = finishedAt };
        await store.UpdateScanAsync(updated, None);
        return updated;
    }

    private static ReviewItem Review(string reason, Severity severity, ReviewState state, Guid artifactId) =>
        new(Guid.NewGuid(), reason, severity, state, $$"""{"id":"{{artifactId}}"}""", DateTimeOffset.UtcNow);

    private static GameArtwork Artwork(Guid gameId, decimal quality, ArtworkVerificationStatus status) =>
        new(Guid.NewGuid(), gameId, ArtworkRole.BoxFront, status, "Synthetic", "fixture", null, "exact-test",
            Confidence.High, 600, 900, 0.6667m, 1234, new string('d', 64), quality, DateTimeOffset.UtcNow);

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(None);
    }
}
