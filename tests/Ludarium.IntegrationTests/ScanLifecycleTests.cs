using System.Runtime.CompilerServices;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Rescans of a library whose content comes and goes, and control of a scan while it runs.
/// </summary>
/// <remarks>
/// Every fixture is synthesized in a temporary directory or in memory; the source files are only
/// ever read by the scan.
/// </remarks>
public sealed class ScanLifecycleTests
{
    private static readonly byte[] NesHeader = [0x4e, 0x45, 0x53, 0x1a, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    [Fact]
    public async Task AFileThatComesBackUnchangedIsPresentAgainWithProvenance()
    {
        var path = NewDirectory();
        var parked = NewDirectory();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(path, "roms", "nes")).FullName, "keep.nes"), NesHeader);
            var share = Directory.CreateDirectory(Path.Combine(path, "roms", "psx"));
            await File.WriteAllBytesAsync(Path.Combine(share.FullName, "Returning.nes"), [.. NesHeader, 7]);
            var store = new SafeScanTests.MemoryStore();
            var root = LibraryRoot.Create("Returning", path, LibraryKind.Rom);
            await store.UpsertLibraryAsync(root, CancellationToken.None);
            var coordinator = new ScanCoordinator(store, new ReadOnlyLibraryFileSystem());

            await ScanAsync(store, coordinator, root, ScanMode.Deep, "mounted");
            var original = await store.FindByPathAsync(root.Id, "roms/psx/Returning.nes", CancellationToken.None);
            Assert.Equal(ArtifactState.Present, original?.State);
            Assert.NotNull(original?.ContentBlobId);

            // The share holding the folder goes away while the rest of the library stays mounted.
            Directory.Move(share.FullName, Path.Combine(parked, "psx"));
            var unmounted = await ScanAsync(store, coordinator, root, ScanMode.Deep, "unmounted");
            Assert.Equal(1, unmounted.DeletedItems);
            Assert.Equal(ArtifactState.Missing, (await store.FindByPathAsync(root.Id, "roms/psx/Returning.nes", CancellationToken.None))?.State);

            // It returns byte for byte with its original timestamp.
            Directory.Move(Path.Combine(parked, "psx"), share.FullName);
            var remounted = await ScanAsync(store, coordinator, root, ScanMode.Deep, "remounted");

            var restored = await store.FindByPathAsync(root.Id, "roms/psx/Returning.nes", CancellationToken.None);
            Assert.Equal(ArtifactState.Present, restored?.State);
            Assert.Equal(original!.Id, restored!.Id);
            Assert.Equal(original.Sha256, restored.Sha256);
            Assert.Equal(0, remounted.NewItems);
            Assert.Equal(0, remounted.DeletedItems);
            Assert.Contains(store.EvidenceFor(restored.Id), item =>
                item.Kind == "presence.restored" && item.Value == $"scan:{remounted.Id:N}" && item.Source == "scan-reconciliation");
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            if (Directory.Exists(parked)) Directory.Delete(parked, true);
        }
    }

    [Fact]
    public async Task AnIntegrityScanDetectsChangedBytesBehindAnIdenticalSizeAndTimestamp()
    {
        var path = NewDirectory();
        try
        {
            var file = Path.Combine(path, "identity.nes");
            await File.WriteAllBytesAsync(file, [.. NesHeader, 1, 2, 3, 4]);
            var store = new SafeScanTests.MemoryStore();
            var root = LibraryRoot.Create("Integrity", path, LibraryKind.Rom);
            await store.UpsertLibraryAsync(root, CancellationToken.None);
            var coordinator = new ScanCoordinator(store, new ReadOnlyLibraryFileSystem());
            await ScanAsync(store, coordinator, root, ScanMode.Integrity, "baseline");
            var baseline = Assert.Single((await store.SearchArtifactsAsync(null, 1, 10, CancellationToken.None)).Items);

            // Silent corruption: one byte differs while the size and modification time are unchanged.
            var timestamp = File.GetLastWriteTimeUtc(file);
            await File.WriteAllBytesAsync(file, [.. NesHeader, 1, 2, 3, 5]);
            File.SetLastWriteTimeUtc(file, timestamp);

            var deep = await ScanAsync(store, coordinator, root, ScanMode.Deep, "deep");
            Assert.Equal(0, deep.ChangedItems);
            var integrity = await ScanAsync(store, coordinator, root, ScanMode.Integrity, "verify");

            Assert.Equal(1, integrity.ChangedItems);
            var changed = Assert.Single((await store.SearchArtifactsAsync(null, 1, 10, CancellationToken.None)).Items);
            Assert.Equal(baseline.Id, changed.Id);
            Assert.NotEqual(baseline.Sha256, changed.Sha256);
            Assert.Contains(await store.ListFindingsAsync(CancellationToken.None), finding =>
                finding.Category == "ChangedVerifiedContent" && finding.ArtifactId == baseline.Id && finding.Severity == Severity.Critical);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task CaseDistinctFilesOnACaseSensitiveMountAreNeverReportedMissing()
    {
        Assert.Same(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal,
            ScanCoordinator.PlatformPathComparer);
        var files = new MemoryLibrary();
        files.Add("roms/nes/Game.nes", [.. NesHeader, 1]);
        files.Add("roms/nes/game.nes", [.. NesHeader, 2]);
        var store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Case sensitive", Path.Combine(Path.GetTempPath(), "ludarium-case-sensitive"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        // The comparer an Unraid/Linux host uses.
        var coordinator = new ScanCoordinator(store, files, StringComparer.Ordinal);

        await ScanAsync(store, coordinator, root, ScanMode.Quick, "first");
        var second = await ScanAsync(store, coordinator, root, ScanMode.Quick, "second");

        Assert.Equal(0, second.DeletedItems);
        var artifacts = (await store.SearchArtifactsAsync(null, 1, 10, CancellationToken.None)).Items;
        Assert.Equal(2, artifacts.Count);
        Assert.All(artifacts, artifact => Assert.Equal(ArtifactState.Present, artifact.State));
    }

    [Fact]
    public async Task APausedScanStopsWithinOneCheckpointKeepsItsProgressAndResumes()
    {
        const int total = 1000;
        const int pauseAt = 300;
        var files = new MemoryLibrary();
        for (var index = 0; index < total; index++) files.Add($"roms/nes/game{index:D4}.nes", [.. NesHeader, (byte)index, (byte)(index >> 8)]);
        var store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Pausable", Path.Combine(Path.GetTempPath(), "ludarium-pausable"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        var coordinator = new ScanCoordinator(store, files);
        var scan = await coordinator.RequestAsync(root.Id, ScanMode.Quick, "pause", CancellationToken.None);
        // The operator pauses through the API, which rewrites the persisted record.
        files.BeforeYield = async index =>
        {
            if (index != pauseAt) return;
            var current = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
            await store.UpdateScanAsync(current with { State = ScanState.Paused, Stage = "Paused" }, CancellationToken.None);
        };

        var run = coordinator.ExecuteAsync(scan.Id, CancellationToken.None);
        var paused = await WaitForAsync(async () =>
            await store.GetScanAsync(scan.Id, CancellationToken.None) is { State: ScanState.Paused, ItemsCompleted: >= pauseAt } current &&
            files.Yielded > pauseAt ? current : null);
        var yieldedWhenPaused = files.Yielded;
        await Task.Delay(TimeSpan.FromMilliseconds(1200));

        Assert.False(run.IsCompleted);
        Assert.Equal(yieldedWhenPaused, files.Yielded);
        Assert.InRange(yieldedWhenPaused, pauseAt + 1, pauseAt + ScanCoordinator.ControlIntervalItems + 1);
        Assert.Equal("Paused", paused.Stage);
        Assert.NotNull(paused.Checkpoint);
        Assert.Equal(paused.ItemsCompleted, yieldedWhenPaused);

        var resumed = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        await store.UpdateScanAsync(resumed with { State = ScanState.Discovering, Stage = "Resuming discovery" }, CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var completed = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Completed, completed.State);
        Assert.Equal(total, completed.ItemsCompleted);
        Assert.Equal(total, (await store.SearchArtifactsAsync(null, 1, 10, CancellationToken.None)).Total);
        // Progress is checkpointed every few hundred files, not rewritten for each one.
        Assert.InRange(store.ScanWrites, 1, 40);
    }

    [Fact]
    public async Task ACancelledScanStopsWithinOneCheckpointAndNeverReconcilesMissingFiles()
    {
        const int total = 1000;
        const int cancelAt = 300;
        var files = new MemoryLibrary();
        for (var index = 0; index < total; index++) files.Add($"roms/nes/game{index:D4}.nes", [.. NesHeader, (byte)index, (byte)(index >> 8)]);
        var store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Cancellable", Path.Combine(Path.GetTempPath(), "ludarium-cancellable"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        // Catalogued earlier and not part of this traversal: only a complete scan may mark it missing.
        var earlier = new Artifact(Guid.NewGuid(), root.Id, "roms/nes/zz-earlier.nes", 17, DateTimeOffset.UtcNow.AddDays(-1),
            ArtifactState.Present, MediaType.Rom, Confidence.Deterministic, null, DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(-1), "iNES", "nes");
        await store.UpsertArtifactAsync(earlier, null, [], CancellationToken.None);
        var coordinator = new ScanCoordinator(store, files);
        var scan = await coordinator.RequestAsync(root.Id, ScanMode.Quick, "cancel", CancellationToken.None);
        files.BeforeYield = async index =>
        {
            if (index == cancelAt) await coordinator.CancelAsync(scan.Id, CancellationToken.None);
        };

        await coordinator.ExecuteAsync(scan.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        var cancelled = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Cancelled, cancelled.State);
        Assert.True(cancelled.CancellationRequested);
        Assert.InRange(files.Yielded, cancelAt + 1, cancelAt + ScanCoordinator.ControlIntervalItems + 1);
        Assert.Equal(files.Yielded, cancelled.ItemsCompleted);
        Assert.NotNull(cancelled.Checkpoint);
        Assert.Equal(ArtifactState.Present, (await store.FindByPathAsync(root.Id, earlier.RelativePath, CancellationToken.None))?.State);
        Assert.Empty(await store.ListJobsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AHostShutdownLeavesTheScanRunnableAndANewWorkerResumesItWithoutDuplicates()
    {
        var files = SyntheticLibrary(1000);
        var store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Restartable", Path.Combine(Path.GetTempPath(), "ludarium-restartable"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        await ShutDownMidScanAndResumeAsync(store, files, root, stopAt: 300, total: 1000);
    }

    internal static MemoryLibrary SyntheticLibrary(int total)
    {
        var files = new MemoryLibrary();
        for (var index = 0; index < total; index++) files.Add($"roms/nes/game{index:D4}.nes", [.. NesHeader, (byte)index, (byte)(index >> 8)]);
        return files;
    }

    /// <summary>
    /// Runs a deep scan, stops the host (its stopping token) mid-traversal, then lets a fresh
    /// coordinator, as after a container restart, pick the scan up and finish it.
    /// </summary>
    internal static async Task ShutDownMidScanAndResumeAsync(ILudariumStore store, MemoryLibrary files, LibraryRoot root, int stopAt, int total)
    {
        using var host = new CancellationTokenSource();
        var scan = await new ScanCoordinator(store, files).RequestAsync(root.Id, ScanMode.Deep, "restart", CancellationToken.None);
        files.BeforeYield = index =>
        {
            if (index == stopAt) host.Cancel();
            return Task.CompletedTask;
        };

        await new ScanCoordinator(store, files).ExecuteAsync(scan.Id, host.Token).WaitAsync(TimeSpan.FromSeconds(60));

        var interrupted = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.True(ScanRuns.IsRunnable(interrupted.State), $"An interrupted scan must stay runnable, was {interrupted.State}.");
        Assert.False(interrupted.CancellationRequested);
        Assert.Null(interrupted.FinishedAt);
        Assert.Equal(ScanRuns.InterruptedStage, interrupted.Stage);
        Assert.NotNull(interrupted.Checkpoint);
        Assert.InRange(interrupted.ItemsCompleted, 1, stopAt + 1);
        var committed = (await store.SearchArtifactsAsync(null, 1, total, CancellationToken.None)).Total;
        Assert.InRange(committed, 1, stopAt + 1);
        Assert.Empty(await store.ListJobsAsync(CancellationToken.None));

        // The restarted worker: a new coordinator and the store's own next-runnable query.
        files.BeforeYield = null;
        files.ResetCounters();
        var next = await store.GetNextRunnableScanAsync(CancellationToken.None);
        Assert.Equal(scan.Id, next?.Id);
        await new ScanCoordinator(store, files).ExecuteAsync(next!.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(120));

        var completed = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Completed, completed.State);
        Assert.Equal(total, completed.ItemsCompleted);
        Assert.Equal(total, completed.NewItems);
        Assert.Equal(0, completed.MovedItems);
        Assert.Equal(0, completed.DeletedItems);
        var artifacts = new List<Artifact>();
        for (var page = 1; ; page++)
        {
            var batch = await store.SearchArtifactsAsync(null, page, 200, CancellationToken.None);
            artifacts.AddRange(batch.Items);
            if (batch.Items.Count == 0 || artifacts.Count >= batch.Total) break;
        }
        Assert.Equal(total, artifacts.Count);
        Assert.Equal(total, artifacts.Select(artifact => artifact.RelativePath).Distinct(StringComparer.Ordinal).Count());
        Assert.All(artifacts, artifact => Assert.Equal(ArtifactState.Present, artifact.State));
        // Work committed before the shutdown is not redone: only the files not yet catalogued are read.
        Assert.Equal(total - committed, files.Opened);
        Assert.Null(await store.GetNextRunnableScanAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AHostShutdownWhilePausedKeepsThePause()
    {
        var files = SyntheticLibrary(600);
        ILudariumStore store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Paused restart", Path.Combine(Path.GetTempPath(), "ludarium-paused-restart"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        var coordinator = new ScanCoordinator(store, files);
        var scan = await coordinator.RequestAsync(root.Id, ScanMode.Quick, "paused-restart", CancellationToken.None);
        files.BeforeYield = async index =>
        {
            if (index == 100)
                Assert.Equal(ScanControlOutcome.Applied, (await store.ControlScanAsync(scan.Id, ScanControl.Pause, CancellationToken.None)).Outcome);
        };
        using var host = new CancellationTokenSource();
        var run = coordinator.ExecuteAsync(scan.Id, host.Token);
        await WaitForAsync(async () =>
            await store.GetScanAsync(scan.Id, CancellationToken.None) is { State: ScanState.Paused, ItemsCompleted: > 0 } current ? current : null);

        await host.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        var stopped = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Paused, stopped.State);
        Assert.Equal("Paused", stopped.Stage);
        Assert.Null(stopped.FinishedAt);
        Assert.Null(await store.GetNextRunnableScanAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OperatorControlsOnlyApplyToScansWhoseStateAllowsThem()
    {
        var store = new SafeScanTests.MemoryStore();
        var root = LibraryRoot.Create("Controls", Path.Combine(Path.GetTempPath(), "ludarium-controls"), LibraryKind.Rom);
        await store.UpsertLibraryAsync(root, CancellationToken.None);
        await AssertScanControlRulesAsync(store, root);
    }

    /// <summary>The pause/resume/cancel state rules every store implementation must enforce.</summary>
    internal static async Task AssertScanControlRulesAsync(ILudariumStore store, LibraryRoot root)
    {
        var none = CancellationToken.None;
        Assert.Equal(ScanControlOutcome.NotFound, (await store.ControlScanAsync(Guid.NewGuid(), ScanControl.Pause, none)).Outcome);
        Assert.Equal(ScanControlOutcome.NotFound, (await store.ControlScanAsync(Guid.NewGuid(), ScanControl.Cancel, none)).Outcome);

        // A finished scan is never reopened, whatever the request.
        foreach (var terminal in new[] { ScanState.Completed, ScanState.Failed, ScanState.Cancelled })
        {
            var finished = await store.CreateScanAsync(root.Id, ScanMode.Deep, $"finished-{terminal}", none);
            await store.UpdateScanAsync(finished with { State = terminal, Stage = terminal.ToString(), FinishedAt = DateTimeOffset.UtcNow }, none);
            foreach (var control in Enum.GetValues<ScanControl>())
            {
                var result = await store.ControlScanAsync(finished.Id, control, none);
                Assert.Equal(ScanControlOutcome.NotAllowed, result.Outcome);
                Assert.Equal(terminal, result.Scan?.State);
            }
            var unchanged = (await store.GetScanAsync(finished.Id, none))!;
            Assert.Equal(terminal, unchanged.State);
            Assert.Equal(terminal.ToString(), unchanged.Stage);
            Assert.False(unchanged.CancellationRequested);
        }

        var running = await store.CreateScanAsync(root.Id, ScanMode.Deep, "running", none);
        // A queued scan has no traversal to pause and nothing to resume.
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Pause, none)).Outcome);
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Resume, none)).Outcome);
        await store.UpdateScanAsync(running with { State = ScanState.Discovering, Stage = "Classifying and hashing", ItemsCompleted = 42 }, none);
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Resume, none)).Outcome);

        var paused = await store.ControlScanAsync(running.Id, ScanControl.Pause, none);
        Assert.Equal(ScanControlOutcome.Applied, paused.Outcome);
        Assert.Equal(ScanState.Paused, paused.Scan?.State);
        Assert.Equal("Paused", paused.Scan?.Stage);
        Assert.Equal(42, paused.Scan?.ItemsCompleted);
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Pause, none)).Outcome);

        var resumed = await store.ControlScanAsync(running.Id, ScanControl.Resume, none);
        Assert.Equal(ScanControlOutcome.Applied, resumed.Outcome);
        Assert.Equal(ScanState.Discovering, resumed.Scan?.State);
        Assert.Equal(42, resumed.Scan?.ItemsCompleted);

        var cancelled = await store.ControlScanAsync(running.Id, ScanControl.Cancel, none);
        Assert.Equal(ScanControlOutcome.Applied, cancelled.Outcome);
        Assert.Equal(ScanState.Cancelling, cancelled.Scan?.State);
        Assert.True(cancelled.Scan?.CancellationRequested);
        // Repeating a cancel is harmless; pausing or resuming a cancelling scan is not allowed.
        Assert.Equal(ScanControlOutcome.Applied, (await store.ControlScanAsync(running.Id, ScanControl.Cancel, none)).Outcome);
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Pause, none)).Outcome);
        Assert.Equal(ScanControlOutcome.NotAllowed, (await store.ControlScanAsync(running.Id, ScanControl.Resume, none)).Outcome);
        var persisted = (await store.GetScanAsync(running.Id, none))!;
        Assert.Equal(ScanState.Cancelling, persisted.State);
        Assert.True(persisted.CancellationRequested);
        Assert.Equal(42, persisted.ItemsCompleted);

        // A paused scan can be cancelled, and the cancel request survives.
        var second = await store.CreateScanAsync(root.Id, ScanMode.Deep, "paused-cancel", none);
        await store.UpdateScanAsync(second with { State = ScanState.Paused, Stage = "Paused" }, none);
        var pausedCancel = await store.ControlScanAsync(second.Id, ScanControl.Cancel, none);
        Assert.Equal(ScanControlOutcome.Applied, pausedCancel.Outcome);
        Assert.Equal(ScanState.Cancelling, pausedCancel.Scan?.State);
        Assert.True(pausedCancel.Scan?.CancellationRequested);
    }

    [Fact]
    public async Task UnknownContentReviewsCloseWhenTheQuestionIsAnsweredAndNeverOverrideTheOperator()
    {
        var path = NewDirectory();
        try
        {
            var misc = Directory.CreateDirectory(Path.Combine(path, "unsorted")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(path, "keep.nes"), NesHeader);
            await File.WriteAllBytesAsync(Path.Combine(misc, "reclassified.dat"), "opaque-synthetic"u8.ToArray());
            await File.WriteAllBytesAsync(Path.Combine(misc, "removed.dat"), "opaque-synthetic-2"u8.ToArray());
            await File.WriteAllBytesAsync(Path.Combine(misc, "operator.dat"), "opaque-synthetic-3"u8.ToArray());
            var store = new SafeScanTests.MemoryStore();
            var root = LibraryRoot.Create("Reviews", path, LibraryKind.Mixed);
            await store.UpsertLibraryAsync(root, CancellationToken.None);
            var coordinator = new ScanCoordinator(store, new ReadOnlyLibraryFileSystem());
            await ScanAsync(store, coordinator, root, ScanMode.Deep, "first");

            async Task<ReviewItem> ReviewOfAsync(string relativePath)
            {
                var artifact = (await store.FindByPathAsync(root.Id, relativePath, CancellationToken.None))!;
                return Assert.Single(await store.ListReviewsAsync(CancellationToken.None),
                    review => review.Id == ReviewIdentity.UnknownContent(artifact.Id));
            }
            Assert.Equal(ReviewState.Open, (await ReviewOfAsync("unsorted/reclassified.dat")).State);
            Assert.Equal(ReviewState.Open, (await ReviewOfAsync("unsorted/removed.dat")).State);
            var operatorReview = await ReviewOfAsync("unsorted/operator.dat");
            await store.ResolveReviewAsync(operatorReview.Id, "Kept as unknown on purpose", "tester", CancellationToken.None);

            // The opaque file turns out to be an iNES image, one file leaves, the operator's file leaves.
            await File.WriteAllBytesAsync(Path.Combine(misc, "reclassified.dat"), [.. NesHeader, 9, 9]);
            File.Delete(Path.Combine(misc, "removed.dat"));
            File.Delete(Path.Combine(misc, "operator.dat"));
            await ScanAsync(store, coordinator, root, ScanMode.Deep, "second");

            var reclassified = await ReviewOfAsync("unsorted/reclassified.dat");
            Assert.Equal(ReviewState.Resolved, reclassified.State);
            Assert.Equal(ReviewIdentity.SystemReclassified, reclassified.Resolution);
            var removed = await ReviewOfAsync("unsorted/removed.dat");
            Assert.Equal(ReviewState.Resolved, removed.State);
            Assert.Equal(ReviewIdentity.SystemMissing, removed.Resolution);
            Assert.Equal("Kept as unknown on purpose", (await ReviewOfAsync("unsorted/operator.dat")).Resolution);

            // Both unknown files return. The system's own closure is reopened; the operator's is not.
            await File.WriteAllBytesAsync(Path.Combine(misc, "removed.dat"), "opaque-synthetic-2"u8.ToArray());
            await File.WriteAllBytesAsync(Path.Combine(misc, "operator.dat"), "opaque-synthetic-3"u8.ToArray());
            await ScanAsync(store, coordinator, root, ScanMode.Deep, "third");

            Assert.Equal(ReviewState.Open, (await ReviewOfAsync("unsorted/removed.dat")).State);
            var stillOperator = await ReviewOfAsync("unsorted/operator.dat");
            Assert.Equal(ReviewState.Resolved, stillOperator.State);
            Assert.Equal("Kept as unknown on purpose", stillOperator.Resolution);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task AnIncompleteBundleReviewClosesWhenTheBundleBecomesComplete()
    {
        var path = NewDirectory();
        try
        {
            var disc = Directory.CreateDirectory(Path.Combine(path, "roms", "psx", "Game")).FullName;
            await File.WriteAllTextAsync(Path.Combine(disc, "game.cue"), "FILE \"game.bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00\n");
            await File.WriteAllBytesAsync(Path.Combine(disc, "other.bin"), Enumerable.Repeat((byte)0x5A, 2352).ToArray());
            var store = new SafeScanTests.MemoryStore();
            var root = LibraryRoot.Create("Bundles", path, LibraryKind.DiscImage);
            await store.UpsertLibraryAsync(root, CancellationToken.None);
            var coordinator = new ScanCoordinator(store, new ReadOnlyLibraryFileSystem());

            await ScanAsync(store, coordinator, root, ScanMode.Deep, "incomplete");
            var bundle = Assert.Single(await store.ListBundlesAsync(CancellationToken.None));
            Assert.Equal(BundleState.Incomplete, bundle.State);
            var review = Assert.Single(await store.ListReviewsAsync(CancellationToken.None), item => item.Reason == "Incomplete bundle");
            Assert.Equal(ReviewIdentity.IncompleteDescriptorBundle(bundle.Id), review.Id);
            Assert.Equal(ReviewState.Open, review.State);

            await File.WriteAllBytesAsync(Path.Combine(disc, "game.bin"), new byte[2352]);
            await ScanAsync(store, coordinator, root, ScanMode.Deep, "complete");

            Assert.Equal(BundleState.Complete, Assert.Single(await store.ListBundlesAsync(CancellationToken.None)).State);
            var closed = Assert.Single(await store.ListReviewsAsync(CancellationToken.None), item => item.Id == review.Id);
            Assert.Equal(ReviewState.Resolved, closed.State);
            Assert.Equal(ReviewIdentity.SystemBundleComplete, closed.Resolution);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task AnIdenticalCopyBesideAPresentOriginalIsASeparateArtifactNotAMove()
    {
        var path = NewDirectory();
        try
        {
            var nes = Directory.CreateDirectory(Path.Combine(path, "roms", "nes")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(nes, "b-original.nes"), [.. NesHeader, 4, 2]);
            var store = new SafeScanTests.MemoryStore();
            var root = LibraryRoot.Create("Copies", path, LibraryKind.Rom);
            await store.UpsertLibraryAsync(root, CancellationToken.None);
            var coordinator = new ScanCoordinator(store, new ReadOnlyLibraryFileSystem());
            await ScanAsync(store, coordinator, root, ScanMode.Deep, "original");
            var original = (await store.FindByPathAsync(root.Id, "roms/nes/b-original.nes", CancellationToken.None))!;

            // A byte-identical copy appears and is enumerated before the original.
            await File.WriteAllBytesAsync(Path.Combine(nes, "a-copy.nes"), [.. NesHeader, 4, 2]);
            var rescan = await ScanAsync(store, coordinator, root, ScanMode.Deep, "copy");

            Assert.Equal(0, rescan.MovedItems);
            Assert.Equal(1, rescan.NewItems);
            Assert.Equal(original.Id, (await store.FindByPathAsync(root.Id, "roms/nes/b-original.nes", CancellationToken.None))?.Id);
            var copy = await store.FindByPathAsync(root.Id, "roms/nes/a-copy.nes", CancellationToken.None);
            Assert.NotNull(copy);
            Assert.NotEqual(original.Id, copy.Id);
            Assert.Equal(2, (await store.GetDuplicatesAsync(CancellationToken.None)).Count);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private static async Task<ScanRun> ScanAsync(SafeScanTests.MemoryStore store, ScanCoordinator coordinator, LibraryRoot root, ScanMode mode, string key)
    {
        var scan = await coordinator.RequestAsync(root.Id, mode, key, CancellationToken.None);
        await coordinator.ExecuteAsync(scan.Id, CancellationToken.None);
        var finished = (await store.GetScanAsync(scan.Id, CancellationToken.None))!;
        Assert.Equal(ScanState.Completed, finished.State);
        return finished;
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe) where T : class
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await probe() is { } value) return value;
            await Task.Delay(20);
        }
        throw new TimeoutException("The scan did not reach the expected state.");
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ludarium-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>An in-memory, read-only library whose traversal can be observed and interrupted.</summary>
    internal sealed class MemoryLibrary : IReadOnlyLibraryFileSystem
    {
        private readonly List<(string Path, byte[] Content)> entries = [];
        private readonly DateTimeOffset modifiedAt = DateTimeOffset.UtcNow.AddDays(-1);
        private int yielded;
        private int opened;
        public Func<int, Task>? BeforeYield { get; set; }
        public int Yielded => Volatile.Read(ref yielded);
        /// <summary>How many times file content was opened (read for classification or hashing).</summary>
        public int Opened => Volatile.Read(ref opened);

        public void Add(string relativePath, byte[] content) => entries.Add((relativePath, content));

        public RootVerification Verify(string path) => new(true, true, true, "Synthetic in-memory library.", HasEntries: entries.Count > 0);

        public async IAsyncEnumerable<FileObservation> EnumerateAsync(LibraryRoot root,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (BeforeYield is { } hook) await hook(index);
                Interlocked.Increment(ref yielded);
                yield return new(entries[index].Path, entries[index].Content.Length, modifiedAt);
            }
        }

        public ValueTask<Stream> OpenReadAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref opened);
            return ValueTask.FromResult<Stream>(new MemoryStream(entries.Single(entry => entry.Path == relativePath).Content, writable: false));
        }

        public void ResetCounters()
        {
            Volatile.Write(ref yielded, 0);
            Volatile.Write(ref opened, 0);
        }

        public string ResolveContainedPath(LibraryRoot root, string relativePath) => Path.Combine(root.Path, relativePath);
    }
}
