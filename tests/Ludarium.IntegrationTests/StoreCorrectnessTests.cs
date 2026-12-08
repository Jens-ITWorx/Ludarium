using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The SQL behind scan control, automatic review closure, the artwork review queue and on-demand
/// refresh jobs, exercised against a real PostgreSQL instance.
/// </summary>
public sealed class StoreCorrectnessTests
{
    [Fact]
    [Trait("Category", "Container")]
    public async Task SystemReviewClosureNeverTouchesOperatorDecisionsAndIsAudited()
    {
        if (!ContainerTestsEnabled) return;
        await using var postgres = await StartAsync("ludarium_review_closure_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);
        var library = LibraryRoot.Create("Review closure", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-review-closure")),
            LibraryKind.Mixed) with
        { IsReadOnly = true, IsAvailable = true };
        await store.UpsertLibraryAsync(library, CancellationToken.None);

        async Task<(Artifact Artifact, ReviewItem Review)> UnknownAsync(string relativePath)
        {
            var artifact = new Artifact(Guid.NewGuid(), library.Id, relativePath, 12, DateTimeOffset.UtcNow.AddDays(-1),
                ArtifactState.Present, MediaType.Unknown, Confidence.None, null, DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(-1), null, null);
            await store.UpsertArtifactAsync(artifact, null, [], CancellationToken.None);
            var review = new ReviewItem(ReviewIdentity.UnknownContent(artifact.Id), "Unknown content", Severity.Notice, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, artifact.RelativePath }), DateTimeOffset.UtcNow.AddDays(-1));
            await store.AddReviewAsync(review, CancellationToken.None);
            return (artifact, review);
        }
        static ReviewItem Find(IReadOnlyList<ReviewItem> reviews, Guid id) => Assert.Single(reviews, item => item.Id == id);

        // A root-level name that starts with '[' used to be bound as JSON and break the lookup.
        var (systemOwned, systemReview) = await UnknownAsync("[BIOS] synthetic.dat");
        var (_, operatorReview) = await UnknownAsync("unsorted/operator.dat");
        var (_, deferredReview) = await UnknownAsync("unsorted/deferred.dat");
        Assert.Equal(systemOwned.Id, (await store.FindByPathAsync(library.Id, "[BIOS] synthetic.dat", CancellationToken.None))?.Id);
        await store.ResolveReviewAsync(operatorReview.Id, "Accepted as unknown", "tester", CancellationToken.None);
        await store.SetReviewStateAsync(deferredReview.Id, ReviewState.Deferred, "tester", CancellationToken.None);

        Assert.Equal(3, await store.MarkMissingExceptAsync(library.Id, new HashSet<string>(), DateTimeOffset.UtcNow, CancellationToken.None));

        var afterMissing = await store.ListReviewsAsync(CancellationToken.None);
        var closed = Find(afterMissing, systemReview.Id);
        Assert.Equal(ReviewState.Resolved, closed.State);
        Assert.Equal(ReviewIdentity.SystemMissing, closed.Resolution);
        Assert.NotNull(closed.ResolvedAt);
        Assert.Equal("Accepted as unknown", Find(afterMissing, operatorReview.Id).Resolution);
        Assert.Equal(ReviewState.Deferred, Find(afterMissing, deferredReview.Id).State);
        Assert.Equal(1, await CountAuditAsync(dataSource, "ReviewResolvedBySystem", systemReview.Id));
        Assert.Equal(0, await CountAuditAsync(dataSource, "ReviewResolvedBySystem", operatorReview.Id));

        // The condition returns: the system's closure is reopened, the operator's decision is not.
        await store.AddReviewAsync(systemReview with { CreatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        await store.AddReviewAsync(operatorReview with { CreatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        var afterReturn = await store.ListReviewsAsync(CancellationToken.None);
        var reopened = Find(afterReturn, systemReview.Id);
        Assert.Equal(ReviewState.Open, reopened.State);
        Assert.Null(reopened.Resolution);
        Assert.Equal(systemReview.CreatedAt.ToUnixTimeMilliseconds(), reopened.CreatedAt.ToUnixTimeMilliseconds());
        Assert.Equal(1, await CountAuditAsync(dataSource, "ReviewReopenedBySystem", systemReview.Id));
        Assert.Equal(ReviewState.Resolved, Find(afterReturn, operatorReview.Id).State);
        Assert.Equal(1, (await store.SearchReviewsAsync(ReviewState.Open, null, 1, 10, CancellationToken.None)).Total);

        Assert.True(await store.ResolveSystemReviewAsync(systemReview.Id, ReviewIdentity.SystemReclassified, CancellationToken.None));
        Assert.False(await store.ResolveSystemReviewAsync(systemReview.Id, ReviewIdentity.SystemReclassified, CancellationToken.None));
        Assert.False(await store.ResolveSystemReviewAsync(deferredReview.Id, ReviewIdentity.SystemReclassified, CancellationToken.None));
        Assert.False(await store.ResolveSystemReviewAsync(operatorReview.Id, ReviewIdentity.SystemReclassified, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ResolveSystemReviewAsync(systemReview.Id, "Accepted", CancellationToken.None));
        Assert.Equal(ReviewIdentity.SystemReclassified, Find(await store.ListReviewsAsync(CancellationToken.None), systemReview.Id).Resolution);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task ScanProgressKeepsControlRequestsAndRefreshJobsOnlyDeduplicateActiveRuns()
    {
        if (!ContainerTestsEnabled) return;
        await using var postgres = await StartAsync("ludarium_scan_control_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);
        var library = LibraryRoot.Create("Scan control", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-scan-control")), LibraryKind.Rom);
        await store.UpsertLibraryAsync(library, CancellationToken.None);

        var scan = await store.CreateScanAsync(library.Id, ScanMode.Deep, "control", CancellationToken.None);
        var running = scan with { State = ScanState.Discovering, Stage = "Classifying and hashing", StartedAt = DateTimeOffset.UtcNow };
        await store.UpdateScanAsync(running, CancellationToken.None);
        // The API records a cancel request from its own (older) copy of the record.
        await store.UpdateScanAsync(running with { CancellationRequested = true, State = ScanState.Cancelling, Stage = "Cancelling" }, CancellationToken.None);

        var persisted = await store.UpdateScanProgressAsync(running with
        {
            ItemsCompleted = 500,
            BytesCompleted = 4096,
            NewItems = 3,
            Checkpoint = "[Collection]/game.nes"
        }, CancellationToken.None);

        Assert.NotNull(persisted);
        Assert.True(persisted.CancellationRequested);
        Assert.Equal(ScanState.Cancelling, persisted.State);
        Assert.Equal("Cancelling", persisted.Stage);
        Assert.Equal(500, persisted.ItemsCompleted);
        Assert.Equal(4096, persisted.BytesCompleted);
        Assert.Equal(3, persisted.NewItems);
        Assert.Equal("[Collection]/game.nes", persisted.Checkpoint);
        Assert.Equal(persisted, await store.GetScanAsync(scan.Id, CancellationToken.None));

        var first = await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", CancellationToken.None);
        Assert.Equal(first.Id, (await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", CancellationToken.None)).Id);
        await store.UpdateJobAsync(first with { State = JobState.Failed, Error = "synthetic failure" }, CancellationToken.None);
        var afterFailure = await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", CancellationToken.None);
        Assert.NotEqual(first.Id, afterFailure.Id);
        Assert.Equal(JobState.Queued, afterFailure.State);
        await store.RequestJobCancellationAsync(afterFailure.Id, CancellationToken.None);
        var afterCancel = await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", CancellationToken.None);
        Assert.NotEqual(afterFailure.Id, afterCancel.Id);
        // A worker holds the run. (Written directly: leasing compares the host-clock schedule with the
        // container's now(), which a lagging Docker VM clock makes nondeterministic.)
        await store.UpdateJobAsync(afterCancel with
        {
            State = JobState.Leased,
            LeaseOwner = "worker",
            LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(5),
            Attempts = 1
        }, CancellationToken.None);
        Assert.Equal(afterCancel.Id, (await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", CancellationToken.None)).Id);
        // Kinds are independent.
        Assert.NotEqual(afterCancel.Id, (await store.EnqueueJobUnlessActiveAsync("ArtworkEnrichment", "{}", CancellationToken.None)).Id);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task OnlyTheSelectedCoverIsReviewedAndAnOperatorChoiceSettlesIt()
    {
        if (!ContainerTestsEnabled) return;
        await using var postgres = await StartAsync("ludarium_artwork_review_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);
        var game = await store.CreateGameAsync("Artwork Review Fixture", "tester", CancellationToken.None);

        GameArtwork Artwork(string platform, decimal quality, ArtworkVerificationStatus status, bool selected) =>
            new(Guid.NewGuid(), game.Id, ArtworkRole.BoxFront, status, "Synthetic", "fixture", null, "exact-test",
                Confidence.High, 600, 900, 0.6667m, 1234, new string('d', 64), quality, DateTimeOffset.UtcNow, selected, platform);

        // A verified cover is shown; a weak candidate lost to it and is not a problem to review.
        await store.UpsertGameArtworkAsync(Artwork("nes", 95m, ArtworkVerificationStatus.AutomaticallyVerified, selected: true), CancellationToken.None);
        await store.UpsertGameArtworkAsync(Artwork("nes", 20m, ArtworkVerificationStatus.NeedsReview, selected: false), CancellationToken.None);
        Assert.Empty(await store.ListArtworkNeedingReviewAsync(CancellationToken.None));
        Assert.Empty(await store.ListArtworkReviewItemsAsync(CancellationToken.None));
        Assert.Equal(0, (await store.GetDashboardSummaryAsync(CancellationToken.None)).ArtworkNeedingReview);

        // A weak cover that is actually shown does need review.
        var weakSelected = Artwork("snes", 40m, ArtworkVerificationStatus.NeedsReview, selected: true);
        var alternative = Artwork("snes", 30m, ArtworkVerificationStatus.NeedsReview, selected: false);
        await store.UpsertGameArtworkAsync(weakSelected, CancellationToken.None);
        await store.UpsertGameArtworkAsync(alternative, CancellationToken.None);
        Assert.Equal(weakSelected.Id, Assert.Single(await store.ListArtworkNeedingReviewAsync(CancellationToken.None)).Id);
        Assert.Equal(weakSelected.Id, Assert.Single(await store.ListArtworkReviewItemsAsync(CancellationToken.None)).Artwork.Id);
        Assert.Equal(1, (await store.GetDashboardSummaryAsync(CancellationToken.None)).ArtworkNeedingReview);

        // An automatic selection (enrichment) keeps the candidate's own verification.
        await store.SelectGameArtworkAsync(game.Id, alternative.Id, CancellationToken.None);
        Assert.Equal(ArtworkVerificationStatus.NeedsReview, (await store.GetSelectedGameArtworkAsync(game.Id, CancellationToken.None, "snes"))?.VerificationStatus);
        Assert.Equal(alternative.Id, Assert.Single(await store.ListArtworkNeedingReviewAsync(CancellationToken.None)).Id);

        // The operator's choice is a manual verification, audited, and leaves the queue.
        await store.SelectGameArtworkAsync(game.Id, weakSelected.Id, CancellationToken.None, operatorActor: "tester");
        var chosen = await store.GetSelectedGameArtworkAsync(game.Id, CancellationToken.None, "snes");
        Assert.Equal(weakSelected.Id, chosen?.Id);
        Assert.Equal(ArtworkVerificationStatus.ManuallyVerified, chosen?.VerificationStatus);
        Assert.Empty(await store.ListArtworkNeedingReviewAsync(CancellationToken.None));
        Assert.Equal(0, (await store.GetDashboardSummaryAsync(CancellationToken.None)).ArtworkNeedingReview);
        Assert.Equal(1, await CountAuditAsync(dataSource, "ArtworkSelected", weakSelected.Id));
        Assert.Single(await store.ListGameArtworkAsync(game.Id, CancellationToken.None), item => item.Selected && item.Platform == "snes");

        // Paging walks the queue in a stable order without gaps or repeats.
        var ids = new List<Guid>();
        foreach (var platform in new[] { "gb", "gba", "gbc", "nds", "n64" })
            await store.UpsertGameArtworkAsync(Artwork(platform, 10m, ArtworkVerificationStatus.NeedsReview, selected: true), CancellationToken.None);
        for (var offset = 0; offset < 10; offset += 2)
            ids.AddRange((await store.ListArtworkReviewItemsAsync(CancellationToken.None, offset, 2)).Select(item => item.Artwork.Id));
        Assert.Equal(5, ids.Count);
        Assert.Equal(5, ids.Distinct().Count());
        Assert.Equal(ids, (await store.ListArtworkNeedingReviewAsync(CancellationToken.None)).Select(item => item.Id));
        Assert.Equal(2, (await store.ListArtworkNeedingReviewAsync(CancellationToken.None, 3, 50)).Count);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task ScanControlsAreGuardedAtomicallyByTheCurrentState()
    {
        if (!ContainerTestsEnabled) return;
        await using var postgres = await StartAsync("ludarium_scan_guard_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);
        var library = LibraryRoot.Create("Scan guard", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-scan-guard")), LibraryKind.Rom);
        await store.UpsertLibraryAsync(library, CancellationToken.None);

        await ScanLifecycleTests.AssertScanControlRulesAsync(store, library);

        // Concurrent pause and cancel requests against one running scan: whichever lands, the scan
        // ends up with the cancel request recorded and is never paused after it was cancelled.
        var raced = await store.CreateScanAsync(library.Id, ScanMode.Deep, "raced", CancellationToken.None);
        await store.UpdateScanAsync(raced with { State = ScanState.Discovering, Stage = "Classifying and hashing" }, CancellationToken.None);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(index =>
            store.ControlScanAsync(raced.Id, index % 2 == 0 ? ScanControl.Pause : ScanControl.Cancel, CancellationToken.None)));
        var final = (await store.GetScanAsync(raced.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Cancelling, final.State);
        Assert.True(final.CancellationRequested);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task AScanInterruptedByAHostShutdownResumesFromPostgresWithoutDuplicates()
    {
        if (!ContainerTestsEnabled) return;
        await using var postgres = await StartAsync("ludarium_scan_restart_test");
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);
        var library = LibraryRoot.Create("Scan restart", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ludarium-scan-restart")), LibraryKind.Rom);
        await store.UpsertLibraryAsync(library, CancellationToken.None);

        await ScanLifecycleTests.ShutDownMidScanAndResumeAsync(store, ScanLifecycleTests.SyntheticLibrary(400), library, stopAt: 150, total: 400);
    }

    private static bool ContainerTestsEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal);

    private static async Task<PostgreSqlContainer> StartAsync(string database)
    {
        var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase(database)
            .WithUsername("ludarium")
            .WithPassword("synthetic-test-password")
            .Build();
        await postgres.StartAsync();
        return postgres;
    }

    private static async Task<long> CountAuditAsync(NpgsqlDataSource dataSource, string action, Guid targetId)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM audit_events WHERE data->>'action'=$1 AND data->>'targetId'=$2");
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue(targetId.ToString());
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
