using Ludarium.Api;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;

namespace Ludarium.IntegrationTests;

/// <summary>Retention removes what the system can recreate and keeps every operator decision.</summary>
public sealed class RetentionTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private readonly string exports = Path.Combine(Path.GetTempPath(), "ludarium-exports", Guid.NewGuid().ToString("N"));

    public RetentionTests() => Directory.CreateDirectory(exports);

    public void Dispose() => Directory.Delete(exports, recursive: true);

    [Fact]
    public async Task OnlyOldSystemAnswersAreForgotten()
    {
        var store = new SafeScanTests.MemoryStore();
        var old = DateTimeOffset.UtcNow.AddDays(-400);
        ReviewItem Review(string resolution, DateTimeOffset resolvedAt, ReviewState state = ReviewState.Resolved) =>
            new(Guid.NewGuid(), "Unknown content", Severity.Notice, state, "{}", resolvedAt, state == ReviewState.Resolved ? resolvedAt : null,
                state == ReviewState.Resolved ? resolution : null);
        var systemOld = Review(ReviewIdentity.SystemReclassified, old);
        var systemRecent = Review(ReviewIdentity.SystemReclassified, DateTimeOffset.UtcNow.AddDays(-2));
        var operatorOld = Review("Keep as unknown: a homebrew tool", old);
        var openOld = Review("", old, ReviewState.Open);
        foreach (var review in new[] { systemOld, systemRecent, operatorOld, openOld }) await store.AddReviewAsync(review, None);

        var result = await MaintenanceJobs.RunRetentionAsync(store, exports, TimeProvider.System, None);

        Assert.Equal(1, result.Reviews);
        var remaining = (await store.ListReviewsAsync(None)).Select(item => item.Id).ToHashSet();
        Assert.DoesNotContain(systemOld.Id, remaining);
        Assert.Contains(systemRecent.Id, remaining);
        Assert.Contains(operatorOld.Id, remaining);
        Assert.Contains(openOld.Id, remaining);
    }

    [Fact]
    public void OnlyExportNamesAreConsideredAndOnlyWhenOld()
    {
        Assert.True(ExportRetention.IsExportName("inventory-20261022-190858-123.json"));
        Assert.True(ExportRetention.IsExportName("SHA256SUMS-20261022-190858-123"));
        Assert.True(ExportRetention.IsExportName("metadata.pegasus-20261022-190858-123.txt"));
        Assert.True(ExportRetention.IsExportName("ludarium-support-20261022-190858.zip"));
        Assert.False(ExportRetention.IsExportName("my-notes.txt"));
        Assert.False(ExportRetention.IsExportName("inventory-latest.json"));

        string Create(string name, int ageDays)
        {
            var path = Path.Combine(exports, name);
            File.WriteAllText(path, "synthetic");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-ageDays));
            return path;
        }
        var stale = Create("game-catalog-20260101-000000-000.json", 60);
        var fresh = Create("game-catalog-20261020-000000-000.json", 2);
        var operatorFile = Create("handwritten-list.json", 400);

        Assert.Equal(1, ExportRetention.Prune(exports, DateTimeOffset.UtcNow.AddDays(-30)));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(operatorFile));
        Assert.Equal(0, ExportRetention.Prune(Path.Combine(exports, "absent"), DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ProvenanceAuditActionsAreProtected() =>
        Assert.Contains("GameCreated", RetentionPolicy.ProtectedAuditActions);
}
