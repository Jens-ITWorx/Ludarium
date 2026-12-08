using System.Diagnostics;
using System.Security.Cryptography;
using Ludarium.Api;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The hash backlog gives files a Quick scan left unhashed their identity, in bounded, resumable
/// slices, and only ever reads them.
/// </summary>
public sealed class HashBacklogTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task FilesAQuickScanLeftUnhashedGetTheirIdentity()
    {
        var (store, files, root) = await QuickScannedAsync(("roms/gb/Alpha.gb", "alpha"), ("roms/gb/Beta.gb", "beta-bytes"));
        Assert.Equal((2L, 15L), await store.CountUnhashedArtifactsAsync(None));

        var result = await Runner(store, files).RunAsync(Guid.Empty, TimeSpan.FromHours(1), 0, () => true, _ => Task.CompletedTask, None);

        Assert.Equal((2, 0, 15L, true), (result.Hashed, result.Skipped, result.Bytes, result.Finished));
        foreach (var artifact in await AllAsync(store))
        {
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(files[artifact.RelativePath])), artifact.Sha256);
            Assert.NotNull(artifact.ContentBlobId);
            Assert.Contains(store.EvidenceFor(artifact.Id), item => item.Kind == "content.sha256" && item.Source == "hash-backlog" && item.Value == artifact.Sha256);
        }
        Assert.Equal((0L, 0L), await store.CountUnhashedArtifactsAsync(None));
        // The source files were only read.
        Assert.Equal("alpha"u8.ToArray(), files["roms/gb/Alpha.gb"]);
    }

    [Fact]
    public async Task AStoppedSliceResumesFromItsCursor()
    {
        var (store, files, _) = await QuickScannedAsync(("a/1.gb", "1"), ("a/2.gb", "22"), ("a/3.gb", "333"));
        var calls = 0;

        var first = await Runner(store, files).RunAsync(Guid.Empty, TimeSpan.FromHours(1), 0, () => calls++ < 1, _ => Task.CompletedTask, None);
        Assert.Equal((1, false), (first.Hashed, first.Finished));

        var rest = await Runner(store, files).RunAsync(first.Cursor, TimeSpan.FromHours(1), 0, () => true, _ => Task.CompletedTask, None);
        Assert.Equal((2, true), (rest.Hashed, rest.Finished));
        Assert.All(await AllAsync(store), artifact => Assert.NotNull(artifact.Sha256));
    }

    [Fact]
    public async Task AnExhaustedBudgetStopsBeforeTheNextFile()
    {
        var (store, files, _) = await QuickScannedAsync(("a/1.gb", "1"));

        var result = await Runner(store, files).RunAsync(Guid.Empty, TimeSpan.Zero, 0, () => true, _ => Task.CompletedTask, None);

        Assert.Equal((0, false, Guid.Empty), (result.Hashed, result.Finished, result.Cursor));
    }

    [Fact]
    public async Task ChangedAndVanishedFilesAreLeftToTheNextScan()
    {
        var (store, files, _) = await QuickScannedAsync(("a/changed.gb", "before"), ("a/gone.gb", "gone"), ("a/same.gb", "same"));
        files.Add("a/changed.gb", "after, and longer");
        files.Remove("a/gone.gb");

        var result = await Runner(store, files).RunAsync(Guid.Empty, TimeSpan.FromHours(1), 0, () => true, _ => Task.CompletedTask, None);

        Assert.Equal((1, 2, true), (result.Hashed, result.Skipped, result.Finished));
        var artifacts = await AllAsync(store);
        Assert.Null(artifacts.Single(item => item.RelativePath == "a/changed.gb").Sha256);
        Assert.Null(artifacts.Single(item => item.RelativePath == "a/gone.gb").Sha256);
        Assert.Equal(ArtifactState.Present, artifacts.Single(item => item.RelativePath == "a/gone.gb").State);
    }

    [Fact]
    public async Task DisabledLibrariesAreNotRead()
    {
        var (store, files, root) = await QuickScannedAsync(("a/1.gb", "1"));
        await store.UpsertLibraryAsync(root with { Enabled = false }, None);

        Assert.Equal((0L, 0L), await store.CountUnhashedArtifactsAsync(None));
        var result = await Runner(store, files).RunAsync(Guid.Empty, TimeSpan.FromHours(1), 0, () => true, _ => Task.CompletedTask, None);
        Assert.Equal((0, true), (result.Hashed, result.Finished));
    }

    [Fact]
    public async Task ReadsArePacedToTheRateCap()
    {
        var limiter = new ByteRateLimiter(10 * 1024 * 1024, TimeProvider.System);
        await using var stream = new RateLimitedReadStream(new MemoryStream(new byte[3 * 1024 * 1024]), limiter);
        var started = Stopwatch.StartNew();

        await ArtifactAnalysis.HashAsync(stream, compatibilityHashes: false, None);

        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(250), $"3 MiB at 10 MiB/s took only {started.Elapsed}.");
    }

    [Theory]
    [InlineData(1, 7, 0, false)]
    [InlineData(1, 7, 1, true)]
    [InlineData(1, 7, 6, true)]
    [InlineData(1, 7, 7, false)]
    [InlineData(22, 6, 23, true)]
    [InlineData(22, 6, 3, true)]
    [InlineData(22, 6, 12, false)]
    [InlineData(4, 4, 15, true)]
    public void TheMaintenanceWindowMayWrapPastMidnight(int start, int end, int hour, bool inside)
    {
        var settings = OperationalSettings.Defaults with { MaintenanceWindowStartHour = start, MaintenanceWindowEndHour = end };
        Assert.Equal(inside, settings.InMaintenanceWindow(new DateTime(2026, 10, 22, hour, 30, 0, DateTimeKind.Local)));
    }

    [Fact]
    public void HashingIsScheduledOnlyWhenThereIsWorkAndNothingRuns()
    {
        var night = new DateTime(2026, 10, 23, 2, 0, 0, DateTimeKind.Local);
        var settings = OperationalSettings.Defaults;
        Assert.True(MaintenanceJobs.HashBacklogDue(settings, 10, active: false, night));
        Assert.False(MaintenanceJobs.HashBacklogDue(settings, 0, active: false, night));
        Assert.False(MaintenanceJobs.HashBacklogDue(settings, 10, active: true, night));
        Assert.False(MaintenanceJobs.HashBacklogDue(settings, 10, active: false, night.AddHours(10)));
        Assert.False(MaintenanceJobs.HashBacklogDue(settings with { HashBacklogEnabled = false }, 10, active: false, night));
    }

    private static HashBacklogRunner Runner(SafeScanTests.MemoryStore store, SyntheticLibrary files) => new(store, files, TimeProvider.System);

    private static async Task<(SafeScanTests.MemoryStore Store, SyntheticLibrary Files, LibraryRoot Root)> QuickScannedAsync(params (string Path, string Text)[] content)
    {
        var (store, files, root, coordinator) = await ClassificationReconciliationTests.CreateAsync("Games");
        foreach (var (path, text) in content) files.Add(path, text);
        var scan = await coordinator.RequestAsync(root.Id, ScanMode.Quick, "quick", None);
        await coordinator.ExecuteAsync(scan.Id, None);
        Assert.All(await AllAsync(store), artifact => Assert.Null(artifact.Sha256));
        return (store, files, root);
    }

    private static async Task<IReadOnlyList<Artifact>> AllAsync(SafeScanTests.MemoryStore store) =>
        (await store.SearchArtifactsAsync(null, 1, 200, None)).Items;
}
