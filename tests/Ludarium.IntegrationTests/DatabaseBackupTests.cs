using Ludarium.Api;
using Ludarium.Application;
using Ludarium.Infrastructure;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Backup naming, listing, retention and scheduling. Writing a real dump needs <c>pg_dump</c> against
/// a live server and is proven by the release gate on the production image.
/// </summary>
public sealed class DatabaseBackupTests : IDisposable
{
    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);
    private const string Connection = "Host=127.0.0.1;Database=ludarium;Username=ludarium;Password=synthetic";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ludarium-backups", Guid.NewGuid().ToString("N"));

    public DatabaseBackupTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void OnlyNamesThisServiceWritesAreBackups()
    {
        Assert.Equal(new DateTimeOffset(2026, 10, 22, 19, 8, 58, TimeSpan.Zero), DatabaseBackupService.CreatedAt("ludarium-20261022T190858Z.dump"));
        Assert.Null(DatabaseBackupService.CreatedAt("pre-games-quickscan-20261022T190858Z.dump"));
        Assert.Null(DatabaseBackupService.CreatedAt("ludarium-20261022T190858Z.dump.partial"));
        Assert.Null(DatabaseBackupService.CreatedAt("ludarium-20261399T999999Z.dump"));
    }

    [Fact]
    public void BackupsAreListedNewestFirstWithTheirChecksums()
    {
        Write("ludarium-20261020T010000Z.dump", "a" + new string('0', 63));
        Write("ludarium-20261022T010000Z.dump", "b" + new string('0', 63));
        File.WriteAllText(Path.Combine(directory, "operator-copy.dump"), "kept");

        var inventory = new DatabaseBackupService(Connection, directory).List();

        Assert.True(inventory.Enabled);
        Assert.Equal(["ludarium-20261022T010000Z.dump", "ludarium-20261020T010000Z.dump"], inventory.Items.Select(item => item.Name));
        Assert.StartsWith("b000", inventory.Items[0].Sha256);
    }

    [Fact]
    public void PruningKeepsTheNewestAndNeverTouchesOtherFiles()
    {
        for (var day = 10; day < 20; day++) Write($"ludarium-202610{day}T010000Z.dump", new string('c', 64));
        File.WriteAllText(Path.Combine(directory, "pre-promotion.dump"), "operator dump");

        var removed = new DatabaseBackupService(Connection, directory).Prune(3);

        Assert.Equal(7, removed);
        Assert.Equal(["ludarium-20261017T010000Z.dump", "ludarium-20261017T010000Z.dump.sha256",
            "ludarium-20261018T010000Z.dump", "ludarium-20261018T010000Z.dump.sha256",
            "ludarium-20261019T010000Z.dump", "ludarium-20261019T010000Z.dump.sha256", "pre-promotion.dump"],
            Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFailedDumpLeavesNothingBehind()
    {
        var service = new DatabaseBackupService(Connection, directory, toolDirectory: Path.Combine(directory, "no-such-tools"));

        await Assert.ThrowsAnyAsync<Exception>(() => service.CreateAsync(7, DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task WithoutADirectoryBackupsAreDisabled()
    {
        var service = new DatabaseBackupService(Connection, null);

        Assert.False(service.Enabled);
        Assert.Equal(new DatabaseBackupInventory(false, null, []).Enabled, service.List().Enabled);
        Assert.Empty(service.List().Items);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(7, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Contains("LUDARIUM_BACKUP_PATH", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFirstBackupRunsAtOnceAndDisabledSchedulingNever()
    {
        var noon = At(2026, 10, 22, 12);
        Assert.NotNull(MaintenanceJobs.BackupSlot(OperationalSettings.Defaults, With(), noon));
        Assert.Null(MaintenanceJobs.BackupSlot(OperationalSettings.Defaults with { BackupIntervalHours = 0 }, With(), noon));
        Assert.Null(MaintenanceJobs.BackupSlot(OperationalSettings.Defaults, new(false, null, []), noon));
    }

    [Fact]
    public void ADailyBackupStaysAtTheStartOfTheWindowInsteadOfDrifting()
    {
        var daily = OperationalSettings.Defaults;
        var last = At(2026, 10, 22, 1, 5);

        // The next night's first pass is due even though the five-minute poll made it just under 24 hours.
        Assert.NotNull(MaintenanceJobs.BackupSlot(daily, With(last), At(2026, 10, 23, 1, 0)));
        Assert.Null(MaintenanceJobs.BackupSlot(daily, With(last), At(2026, 10, 22, 6, 0)));
        Assert.Null(MaintenanceJobs.BackupSlot(daily, With(last), At(2026, 10, 22, 23, 0)));
    }

    [Fact]
    public void ABackupTakenInTheDayMovesBackToTheNightWindow()
    {
        var daily = OperationalSettings.Defaults;
        var midday = At(2026, 10, 22, 11, 47);

        Assert.Null(MaintenanceJobs.BackupSlot(daily, With(midday), At(2026, 10, 22, 23, 0)));
        Assert.NotNull(MaintenanceJobs.BackupSlot(daily, With(midday), At(2026, 10, 23, 1, 0)));
    }

    [Fact]
    public void AMissedWindowIsCaughtUpOnceOverdue()
    {
        var daily = OperationalSettings.Defaults;
        var last = At(2026, 10, 22, 1, 5);

        // The host was down all night. The backup waits a little in case the day is short, then runs.
        Assert.Null(MaintenanceJobs.BackupSlot(daily, With(last), At(2026, 10, 23, 10, 0)));
        var catchUp = MaintenanceJobs.BackupSlot(daily, With(last), At(2026, 10, 23, 14, 0));
        Assert.NotNull(catchUp);
        // The next night still gets its own backup, under its own key.
        var nextNight = MaintenanceJobs.BackupSlot(daily, With(At(2026, 10, 23, 14, 5)), At(2026, 10, 24, 1, 0));
        Assert.NotNull(nextNight);
        Assert.NotEqual(catchUp, nextNight);
    }

    [Fact]
    public void AWindowPastMidnightGetsOneBackup()
    {
        var wrapped = OperationalSettings.Defaults with { MaintenanceWindowStartHour = 22, MaintenanceWindowEndHour = 12 };
        var key = MaintenanceJobs.BackupSlot(wrapped, With(At(2026, 10, 21, 22, 0)), At(2026, 10, 22, 22, 0));

        Assert.NotNull(key);
        Assert.Equal(key, MaintenanceJobs.BackupSlot(wrapped, With(At(2026, 10, 21, 22, 0)), At(2026, 10, 23, 3, 0)));
        // Ten hours later in the same long window the backup that ran there keeps it satisfied.
        Assert.Null(MaintenanceJobs.BackupSlot(wrapped, With(At(2026, 10, 22, 22, 0)), At(2026, 10, 23, 11, 0)));
    }

    [Fact]
    public void AWeeklyBackupWaitsForItsOwnNight()
    {
        var weekly = OperationalSettings.Defaults with { BackupIntervalHours = 168 };
        var last = At(2026, 10, 20, 1, 5);

        Assert.Null(MaintenanceJobs.BackupSlot(weekly, With(last), At(2026, 10, 26, 1, 0)));
        Assert.NotNull(MaintenanceJobs.BackupSlot(weekly, With(last), At(2026, 10, 27, 1, 0)));
    }

    [Fact]
    public void ShortIntervalsAndAnAllDayWindowUseFixedSlots()
    {
        var sixHours = OperationalSettings.Defaults with { BackupIntervalHours = 6 };
        Assert.Null(MaintenanceJobs.BackupSlot(sixHours, With(At(2026, 10, 22, 6, 30)), At(2026, 10, 22, 11, 0)));
        Assert.NotNull(MaintenanceJobs.BackupSlot(sixHours, With(At(2026, 10, 22, 6, 30)), At(2026, 10, 22, 12, 0)));

        var allDay = OperationalSettings.Defaults with { MaintenanceWindowStartHour = 3, MaintenanceWindowEndHour = 3 };
        Assert.Null(MaintenanceJobs.BackupSlot(allDay, With(At(2026, 10, 22, 0, 5)), At(2026, 10, 22, 23, 0)));
        Assert.NotNull(MaintenanceJobs.BackupSlot(allDay, With(At(2026, 10, 22, 23, 55)), At(2026, 10, 23, 0, 0)));
    }

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private DatabaseBackupInventory With(params DateTimeOffset[] created) =>
        new(true, directory, created.Select(time => new DatabaseBackup("x", 1, time, null)).ToArray());

    [Fact]
    public void SettingsWrittenBeforeBackupsExistedReadWithTheDefaults()
    {
        const string legacy = """{"reviewRetentionDays":180,"auditRetentionDays":365,"exportRetentionDays":30,"defaultPageSize":50,"defaultScanMode":0,"version":4,"updatedAt":"2026-10-01T00:00:00+00:00"}""";
        var settings = System.Text.Json.JsonSerializer.Deserialize<OperationalSettings>(legacy, WebJson)!;
        Assert.Equal((24, 7, 4L), (settings.BackupIntervalHours, settings.BackupRetentionCount, settings.Version));
    }

    private void Write(string name, string checksum)
    {
        File.WriteAllText(Path.Combine(directory, name), "synthetic dump");
        File.WriteAllText(Path.Combine(directory, name + ".sha256"), $"{checksum}  {name}\n");
    }
}
