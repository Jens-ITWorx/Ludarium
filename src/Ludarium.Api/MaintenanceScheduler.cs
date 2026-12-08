using System.Text.Json;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;

namespace Ludarium.Api;

/// <summary>Job kinds the maintenance scheduler enqueues.</summary>
public static class MaintenanceJobs
{
    public const string DatabaseBackup = "DatabaseBackup";
    public const string HashBacklog = "HashBacklog";
    public const string Retention = "Retention";

    /// <summary>Apply the review, audit and export retention periods once.</summary>
    public static async Task<RetentionResult> RunRetentionAsync(ILudariumStore store, string? exportRoot, TimeProvider clock, CancellationToken cancellationToken)
    {
        var settings = await store.GetOperationalSettingsAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var result = await store.ApplyRetentionAsync(now.AddDays(-settings.ReviewRetentionDays), now.AddDays(-settings.AuditRetentionDays), cancellationToken);
        return result with { Exports = ExportRetention.Prune(exportRoot, now.AddDays(-settings.ExportRetentionDays)) };
    }

    /// <summary>How long one hash-backlog job runs before it hands over to a continuation job.</summary>
    public static readonly TimeSpan HashSlice = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ControlInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The payload of a hash-backlog job: where to continue and whether the window binds it.</summary>
    public sealed record HashBacklogPayload(Guid? After = null, bool Scheduled = false);

    public static string HashPayload(Guid after, bool scheduled) => JsonSerializer.Serialize(new HashBacklogPayload(after, scheduled), Web);

    /// <summary>
    /// Run one slice of the hash backlog. The slice stops early when a scan is waiting, the operator
    /// cancels, or a scheduled run leaves the maintenance window; unless cancelled or out of the window
    /// it enqueues its continuation, which the worker runs after any waiting scan.
    /// </summary>
    public static async Task RunHashBacklogAsync(IServiceProvider services, ILudariumStore store, BackgroundJob job, TimeProvider clock, CancellationToken cancellationToken)
    {
        var settings = await store.GetOperationalSettingsAsync(cancellationToken);
        var payload = JsonSerializer.Deserialize<HashBacklogPayload>(job.PayloadJson, Web) ?? new();
        var (remaining, _) = await store.CountUnhashedArtifactsAsync(cancellationToken);
        var current = job with { ItemsTotal = remaining, ItemsCompleted = 0, UpdatedAt = clock.GetUtcNow() };
        await store.UpdateJobAsync(current, cancellationToken);
        var stop = false;
        var outOfWindow = false;
        var lastControl = clock.GetTimestamp();
        var runner = new HashBacklogRunner(store, services.GetRequiredService<IReadOnlyLibraryFileSystem>(), clock);
        var result = await runner.RunAsync(payload.After ?? Guid.Empty, HashSlice, settings.HashRateMegabytesPerSecond * 1024L * 1024L,
            () => !stop, async done =>
            {
                current = current with { ItemsCompleted = done, LeaseUntil = clock.GetUtcNow().AddMinutes(2), UpdatedAt = clock.GetUtcNow() };
                await store.UpdateJobAsync(current, cancellationToken);
                if (clock.GetElapsedTime(lastControl) < ControlInterval) return;
                lastControl = clock.GetTimestamp();
                if ((await store.GetJobAsync(job.Id, cancellationToken))?.CancellationRequested == true)
                    throw new OperationCanceledException("Hashing was cancelled by the operator.");
                outOfWindow = payload.Scheduled && !settings.InMaintenanceWindow(clock.GetLocalNow().DateTime);
                stop = outOfWindow || await store.GetNextRunnableScanAsync(cancellationToken) is not null;
            }, cancellationToken);
        await store.UpdateJobAsync(current with
        {
            State = JobState.Completed,
            ItemsCompleted = result.Hashed + result.Skipped,
            LeaseOwner = null,
            LeaseUntil = null,
            UpdatedAt = clock.GetUtcNow()
        }, cancellationToken);
        if (!result.Finished && !outOfWindow)
            await store.EnqueueJobAsync(HashBacklog, HashPayload(result.Cursor, payload.Scheduled), $"hash-backlog:{job.Id:N}:next", cancellationToken);
    }

    /// <summary>
    /// The idempotency key of a library's nightly scan. A window that wraps past midnight belongs to
    /// the night it opened, so the key uses the date the window started.
    /// </summary>
    public static string NightlyScanKey(Guid libraryId, OperationalSettings settings, DateTime localNow) =>
        $"nightly:{libraryId:N}:{WindowNight(settings, localNow):yyyyMMdd}";

    private static DateTime WindowNight(OperationalSettings settings, DateTime localNow) =>
        settings.MaintenanceWindowStartHour > settings.MaintenanceWindowEndHour && localNow.Hour < settings.MaintenanceWindowEndHour
            ? localNow.Date.AddDays(-1) : localNow.Date;

    /// <summary>Whether the scheduler should start hashing now.</summary>
    public static bool HashBacklogDue(OperationalSettings settings, long unhashed, bool active, DateTime localNow) =>
        settings.HashBacklogEnabled && unhashed > 0 && !active && settings.InMaintenanceWindow(localNow);

    /// <summary>
    /// How far a backup of more than a day may run ahead of its interval, so one taken late still
    /// leaves its own night due. It is also how long past its interval a missed backup waits before it
    /// runs outside the window.
    /// </summary>
    private static readonly TimeSpan BackupSlack = TimeSpan.FromHours(12);

    /// <summary>
    /// The idempotency key of the backup due now, or null when none is. The newest backup, manual or
    /// scheduled, counts. Every instance and every restart computes the same key.
    /// </summary>
    /// <remarks>
    /// A daily or longer interval belongs in the maintenance window, once per window, so it neither
    /// drifts with the scheduler's polling nor follows a restart into the day. A backup that missed its
    /// window because the host was down runs as soon as it is overdue. Shorter intervals, and a window
    /// that is open all day, use fixed slots counted from the epoch.
    /// </remarks>
    public static string? BackupSlot(OperationalSettings settings, DatabaseBackupInventory inventory, DateTimeOffset localNow)
    {
        var hours = settings.BackupIntervalHours;
        if (hours <= 0 || !inventory.Enabled) return null;
        var slot = localNow.ToUnixTimeSeconds() / 3600 / hours;
        if (inventory.Items.Count == 0) return $"backup:{hours}h:{slot}";
        var newest = inventory.Items[0].CreatedAt;
        if (hours < 24 || settings.MaintenanceWindowStartHour == settings.MaintenanceWindowEndHour)
            return newest.ToUnixTimeSeconds() / 3600 / hours < slot ? $"backup:{hours}h:{slot}" : null;

        var interval = TimeSpan.FromHours(hours);
        var age = localNow - newest;
        var opened = new DateTimeOffset(WindowNight(settings, localNow.DateTime).AddHours(settings.MaintenanceWindowStartHour), localNow.Offset);
        if (settings.InMaintenanceWindow(localNow.DateTime) && newest < opened && (hours <= 24 || age >= interval - BackupSlack))
            return $"backup:{hours}h:window:{opened:yyyyMMddHH}";
        return age >= interval + BackupSlack ? $"backup:{hours}h:overdue:{newest.ToUnixTimeSeconds()}" : null;
    }
}

/// <summary>
/// Enqueues recurring maintenance work on the durable job queue. It only decides when; the scan
/// worker runs the jobs, so a restart or a second instance never runs the same slot twice.
/// </summary>
public sealed class MaintenanceScheduler(IServiceProvider services, DiskSpaceMonitor disks, TimeProvider clock, ILogger<MaintenanceScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private string lastDiskState = DiskSpacePolicy.Ok;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup, migrations and an interrupted scan settle first.
        await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken);
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                using var scope = services.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<ILudariumStore>();
                var settings = await store.GetOperationalSettingsAsync(stoppingToken);
                var backups = scope.ServiceProvider.GetRequiredService<DatabaseBackupService>();
                var now = clock.GetUtcNow();
                if (MaintenanceJobs.BackupSlot(settings, backups.List(), clock.GetLocalNow()) is { } backupSlot)
                    await store.EnqueueJobAsync(MaintenanceJobs.DatabaseBackup, "{\"trigger\":\"schedule\"}", backupSlot, stoppingToken);
                // Scans and hashing grow the write-ahead log, so they wait while the disk is nearly full.
                var diskCritical = CheckDiskSpace();
                var localNow = clock.GetLocalNow().DateTime;
                if (settings.InMaintenanceWindow(localNow))
                    await store.EnqueueJobAsync(MaintenanceJobs.Retention, "{}", $"retention:{localNow:yyyyMMdd}", stoppingToken);
                if (!diskCritical && settings.NightlyScanEnabled && settings.InMaintenanceWindow(localNow))
                {
                    // One Quick scan per enabled library per night; the key makes repeats and restarts no-ops.
                    var coordinator = scope.ServiceProvider.GetRequiredService<IScanCoordinator>();
                    foreach (var library in (await store.ListLibrariesAsync(stoppingToken)).Where(library => library.Enabled))
                        await coordinator.RequestAsync(library.Id, ScanMode.Quick, MaintenanceJobs.NightlyScanKey(library.Id, settings, localNow), stoppingToken);
                }
                if (!diskCritical && settings.HashBacklogEnabled && settings.InMaintenanceWindow(clock.GetLocalNow().DateTime))
                {
                    var active = (await store.ListJobsAsync(stoppingToken)).Any(job =>
                        job.Kind == MaintenanceJobs.HashBacklog && job.State is JobState.Queued or JobState.Leased);
                    var (unhashed, _) = await store.CountUnhashedArtifactsAsync(stoppingToken);
                    if (MaintenanceJobs.HashBacklogDue(settings, unhashed, active, clock.GetLocalNow().DateTime))
                        await store.EnqueueJobAsync(MaintenanceJobs.HashBacklog, MaintenanceJobs.HashPayload(Guid.Empty, scheduled: true),
                            $"hash-backlog:{clock.GetLocalNow():yyyyMMdd}:{now.ToUnixTimeSeconds() / 3600}", stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogWarning(exception, "Maintenance scheduling pass failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Logs each change of disk state once and says whether the disk is critically full.</summary>
    private bool CheckDiskSpace()
    {
        var status = disks.Status();
        var state = status.State;
        if (state != lastDiskState)
        {
            lastDiskState = state;
            var volumes = string.Join(", ", status.Volumes.Where(volume => volume.State is DiskSpacePolicy.Low or DiskSpacePolicy.Critical)
                .Select(volume => $"{volume.Name}: {volume.FreeBytes} bytes free"));
            if (logger.IsEnabled(LogLevel.Warning) && state is DiskSpacePolicy.Low or DiskSpacePolicy.Critical)
                logger.LogWarning("Disk space is {State}. {Volumes}", state, volumes);
        }
        return status.State == DiskSpacePolicy.Critical;
    }
}
