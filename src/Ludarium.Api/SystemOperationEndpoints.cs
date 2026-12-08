using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Ludarium.Api;
using Yarp.ReverseProxy.Forwarder;

namespace Ludarium.Api;

/// <summary>Status, health, metrics, settings, backups and the hash backlog.</summary>
internal static class SystemOperationEndpoints
{
    public static void MapSystemOperationEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/system/status", async (ILudariumStore store, SystemSummaryCache cache, CancellationToken ct) =>
        {
            var summary = await cache.Dashboard.GetAsync(store.GetDashboardSummaryAsync, ct);
            return Results.Ok(new
            {
                version = ReleaseIdentity.Version,
                schemaVersion = PostgresStore.CurrentSchemaVersion,
                summary.Libraries,
                summary.Artifacts,
                summary.PresentArtifacts,
                summary.Games,
                summary.Releases,
                summary.Bundles,
                summary.TotalBytes,
                summary.HashedArtifacts,
                summary.RecognizedArtifacts,
                summary.UnknownArtifacts,
                summary.MissingArtifacts,
                summary.DuplicateArtifacts,
                summary.DuplicateBytes,
                summary.OpenReviews,
                summary.OpenReviewRecords,
                summary.ArtworkNeedingReview,
                summary.CriticalFindings,
                summary.ActiveScans,
                summary.RootsRequiringAttention,
                summary.ExcludedSupportGames,
                summary.UnresolvedGameCandidates,
                summary.LastFullScanAt,
                summary.LastIncrementalScanAt,
                summary.CatalogImportedWithoutScan,
                summary.ConfidencePercent
            });
        });
        api.MapGet("/system/metrics", async (ILudariumStore store, CancellationToken ct) =>
        {
            // Counting happens in one SQL aggregate; only the handful of provider snapshots is still loaded.
            var counts = await store.GetSystemMetricsCountsAsync(ct);
            var providers = await store.ListProviderSnapshotsAsync(ct);
            return Results.Ok(new
            {
                capturedAt = DateTimeOffset.UtcNow,
                jobs = new { queued = counts.QueuedJobs, active = counts.ActiveJobs, failed = counts.FailedJobs, total = counts.TotalJobs },
                scans = new { active = counts.ActiveScans, failed = counts.FailedScans, averageItemsPerSecond = counts.AverageScanItemsPerSecond },
                review = new { groups = counts.ReviewGroups, items = counts.ReviewItems, estimatedBytes = counts.ReviewEstimatedBytes },
                artwork = new { needingReview = counts.ArtworkNeedingReview, averageQuality = counts.AverageArtworkQuality },
                providers = new { configured = providers.Count, degraded = providers.Count(provider => provider.State is "Degraded" or "Offline" || provider.ExpiresAt <= DateTimeOffset.UtcNow), lastSuccessfulSync = providers.Where(provider => provider.LastSuccessfulSyncAt is not null).Select(provider => provider.LastSuccessfulSyncAt).OrderDescending().FirstOrDefault() }
            });
        });
        api.MapGet("/system/storage", (ILudariumStore store, SystemSummaryCache cache, CancellationToken ct) =>
            cache.Storage.GetAsync(store.GetStorageSummaryAsync, ct));
        api.MapGet("/system/health", async (ILudariumStore store, ICatalogStore catalogs, IGameProviderHub providers, WorkerHeartbeat heartbeat, DiskSpaceMonitor disks, CancellationToken ct) =>
        {
            var catalogHealth = await EndpointHelpers.CatalogHealthAsync(store, catalogs, providers, ct);
            return (await store.GetHealthSummaryAsync(ct)) with
            {
                Worker = heartbeat.Status(),
                Catalogs = new CatalogHealthSummary(catalogHealth.State, catalogHealth.Issues.Count),
                Disk = disks.Status()
            };
        });
        api.MapGet("/system/catalog-health", (ILudariumStore store, ICatalogStore catalogs, IGameProviderHub providers, CancellationToken ct) =>
            EndpointHelpers.CatalogHealthAsync(store, catalogs, providers, ct));
        api.MapGet("/system/playability", (ILudariumStore store, CancellationToken ct) => store.GetPlayabilitySummaryAsync(ct));
        api.MapGet("/system/settings", (ILudariumStore store, CancellationToken ct) => store.GetOperationalSettingsAsync(ct));
        // ADR 0101 phase 1: the proposal only. Read-only; nothing moves and no approval exists yet.
        api.MapGet("/system/rom-organisation/plan", async (string? platform, RomOrganisationPlanner planner, TimeProvider time, CancellationToken ct) =>
        {
            var plan = await planner.BuildAsync(platform, ct);
            return Results.Ok(new
            {
                digest = plan.Digest,
                generatedAt = time.GetUtcNow(),
                moves = plan.Moves,
                review = plan.Review,
                summary = plan.Summary
            });
        });
        api.MapGet("/system/cheats", (GameCheatCatalog cheats, CancellationToken ct) => cheats.StatusAsync(ct));
        api.MapPost("/system/cheats/refresh", (GameCheatCatalog cheats, CancellationToken ct) => cheats.RefreshAsync(ct));
        api.MapPut("/system/settings", async (UpdateOperationalSettings request, ILudariumStore store, CancellationToken ct) =>
        {
            try
            {
                // Fields an older client does not send keep their stored value.
                var current = await store.GetOperationalSettingsAsync(ct);
                var settings = new OperationalSettings(request.ReviewRetentionDays, request.AuditRetentionDays, request.ExportRetentionDays,
                    request.DefaultPageSize, request.DefaultScanMode, request.ExpectedVersion, DateTimeOffset.UtcNow,
                    request.BackupIntervalHours ?? current.BackupIntervalHours, request.BackupRetentionCount ?? current.BackupRetentionCount,
                    request.HashBacklogEnabled ?? current.HashBacklogEnabled, request.HashRateMegabytesPerSecond ?? current.HashRateMegabytesPerSecond,
                    request.MaintenanceWindowStartHour ?? current.MaintenanceWindowStartHour, request.MaintenanceWindowEndHour ?? current.MaintenanceWindowEndHour,
                    request.NightlyScanEnabled ?? current.NightlyScanEnabled);
                return Results.Ok(await store.SaveOperationalSettingsAsync(settings, request.ExpectedVersion, ct));
            }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message, "Settings changed"); }
        });
        api.MapGet("/emulator-settings", async (IEmulatorSettingsStore settings, CancellationToken ct) =>
        {
            var stored = await settings.ListPlatformEmulatorSettingsAsync(ct);
            return Results.Ok(new EmulatorSettingsOverview(EmulatorSettingsPolicy.Options, BrowserPlayPolicy.DescribePlatforms()
                .Select(platform => PlatformSettings(platform.Platform, stored.GetValueOrDefault(platform.Platform))).ToArray()));
        });
        api.MapPut("/emulator-settings/platforms/{platform}", async (string platform, UpdateEmulatorSettings request,
            IEmulatorSettingsStore settings, CancellationToken ct) =>
        {
            if (BrowserPlayPolicy.GetPlatform(platform) is not { } known) return Results.NotFound();
            if (!EmulatorSettingsPolicy.IsConfigurable(known.Platform))
                return ApiProblem.Conflict($"{known.Platform} uses a dedicated player without these settings.", "Not configurable");
            if (EmulatorSettingsPolicy.Validate(request.Values) is { } invalid) return ApiProblem.BadRequest(invalid);
            try
            {
                var saved = await settings.SavePlatformEmulatorSettingsAsync(known.Platform, request.Values, request.ExpectedVersion, "local-admin", ct);
                return Results.Ok(PlatformSettings(known.Platform, saved));
            }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message, "Settings changed"); }
        });
        api.MapGet("/system/backups", (DatabaseBackupService backups) => backups.List());
        api.MapGet("/system/hash-backlog", async (ILudariumStore store, CancellationToken ct) =>
        {
            var (files, bytes) = await store.CountUnhashedArtifactsAsync(ct);
            var job = (await store.ListJobsAsync(ct)).Where(item => item.Kind == MaintenanceJobs.HashBacklog)
                .OrderByDescending(item => item.UpdatedAt).FirstOrDefault();
            return Results.Ok(new { files, bytes, job });
        });
        api.MapPost("/system/hash-backlog", async (ILudariumStore store, CancellationToken ct) =>
        {
            // An operator run is not bound to the maintenance window; it still yields to scans and is rate limited.
            var job = await store.EnqueueJobUnlessActiveAsync(MaintenanceJobs.HashBacklog, MaintenanceJobs.HashPayload(Guid.Empty, scheduled: false), ct);
            return Results.Accepted($"/api/v1/jobs/{job.Id}", job);
        });
        api.MapPost("/system/backups", async (DatabaseBackupService backups, ILudariumStore store, CancellationToken ct) =>
        {
            if (!backups.Enabled)
                return ApiProblem.Conflict("Set LUDARIUM_BACKUP_PATH to a mounted, writable directory.", "Backups are not configured");
            // One manual backup at a time: a second request returns the job that is already waiting or running.
            var job = await store.EnqueueJobUnlessActiveAsync(MaintenanceJobs.DatabaseBackup, "{\"trigger\":\"manual\"}", ct);
            return Results.Accepted($"/api/v1/jobs/{job.Id}", job);
        });
    }

    private static EmulatorPlatformSettings PlatformSettings(string platform, EmulatorSettingValues? stored)
    {
        var core = BrowserPlayPolicy.GetPlatform(platform)?.Core;
        return new(platform, BrowserPlayPolicy.EmulatorName(core), EmulatorSettingsPolicy.IsConfigurable(platform),
            stored?.Values ?? new Dictionary<string, string>(), stored?.Version ?? 0);
    }
}
