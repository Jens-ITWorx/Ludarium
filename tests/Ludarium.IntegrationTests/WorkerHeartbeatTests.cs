using Ludarium.Api;
using Ludarium.Application;

namespace Ludarium.IntegrationTests;

/// <summary>How the health endpoint tells a busy worker from a stalled one, and when nightly scans are keyed.</summary>
public sealed class WorkerHeartbeatTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 22, 20, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void BusyWorkIsStalledOnlyAfterLongSilence()
    {
        var clock = new ManualClock();
        var heartbeat = new WorkerHeartbeat(clock);
        Assert.Equal("Starting", heartbeat.Status().State);

        heartbeat.Working("scan 1");
        clock.Now += WorkerHeartbeat.StallAfter - TimeSpan.FromSeconds(1);
        Assert.Equal(("Working", "scan 1"), (heartbeat.Status().State, heartbeat.Status().Activity));

        clock.Now += TimeSpan.FromSeconds(2);
        Assert.Equal("Stalled", heartbeat.Status().State);

        // Progress clears the stall.
        heartbeat.Working("scan 1");
        Assert.Equal("Working", heartbeat.Status().State);
        heartbeat.Idle();
        Assert.Equal(("Idle", clock.Now), (heartbeat.Status().State, heartbeat.Status().LastProgressAt!.Value));
    }

    [Fact]
    public void AnIdleLoopThatStopsBeatingIsStalledToo()
    {
        var clock = new ManualClock();
        var heartbeat = new WorkerHeartbeat(clock);
        heartbeat.Idle();
        clock.Now += WorkerHeartbeat.StallAfter;
        Assert.Equal("Stalled", heartbeat.Status().State);
    }

    [Fact]
    public void ANightThatWrapsPastMidnightIsOneNight()
    {
        var library = Guid.NewGuid();
        var wrapping = OperationalSettings.Defaults with { MaintenanceWindowStartHour = 23, MaintenanceWindowEndHour = 5 };
        var evening = MaintenanceJobs.NightlyScanKey(library, wrapping, new DateTime(2026, 10, 22, 23, 30, 0));
        var morning = MaintenanceJobs.NightlyScanKey(library, wrapping, new DateTime(2026, 10, 23, 2, 0, 0));
        var nextNight = MaintenanceJobs.NightlyScanKey(library, wrapping, new DateTime(2026, 10, 23, 23, 5, 0));

        Assert.Equal(evening, morning);
        Assert.NotEqual(morning, nextNight);
        Assert.Equal($"nightly:{library:N}:20261022", evening);
        // A window within one day is keyed by that day.
        Assert.Equal($"nightly:{library:N}:20261023", MaintenanceJobs.NightlyScanKey(library, OperationalSettings.Defaults, new DateTime(2026, 10, 23, 2, 0, 0)));
    }

    [Fact]
    public async Task ANightlyScanIsRequestedOncePerLibraryPerNight()
    {
        var (store, files, root, coordinator) = await ClassificationReconciliationTests.CreateAsync("Games");
        files.Add("roms/gb/A.gb", "a");
        var key = MaintenanceJobs.NightlyScanKey(root.Id, OperationalSettings.Defaults, new DateTime(2026, 10, 23, 2, 0, 0));

        var first = await coordinator.RequestAsync(root.Id, Ludarium.Domain.ScanMode.Quick, key, CancellationToken.None);
        var again = await coordinator.RequestAsync(root.Id, Ludarium.Domain.ScanMode.Quick, key, CancellationToken.None);

        Assert.Equal(first.Id, again.Id);
        Assert.Single(await store.ListScansAsync(CancellationToken.None));
    }
}
