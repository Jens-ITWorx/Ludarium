using Ludarium.Application;

namespace Ludarium.Api;

/// <summary>
/// The last moment the background worker made progress, and on what. The worker beats on every idle
/// pass and, while it runs a scan or job, whenever that work's recorded progress moves. A worker that
/// is busy without progress for <see cref="StallAfter"/> is reported as stalled.
/// </summary>
public sealed class WorkerHeartbeat(TimeProvider clock)
{
    /// <summary>
    /// Longer than one file of the largest kind takes to hash at the default rate, the one unit of
    /// work that reports no progress until it ends.
    /// </summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(30);

    private readonly Lock gate = new();
    private DateTimeOffset? lastProgressAt;
    private string activity = "starting";
    private bool busy;

    public void Idle() => Set("idle", busy: false);

    public void Working(string description) => Set(description, busy: true);

    public WorkerStatus Status()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var quiet = lastProgressAt is null ? TimeSpan.Zero : now - lastProgressAt.Value;
            var state = lastProgressAt is null ? "Starting" : busy && quiet >= StallAfter ? "Stalled" : busy ? "Working" : quiet >= StallAfter ? "Stalled" : "Idle";
            return new(state, activity, lastProgressAt);
        }
    }

    private void Set(string description, bool busy)
    {
        lock (gate)
        {
            activity = description;
            this.busy = busy;
            lastProgressAt = clock.GetUtcNow();
        }
    }
}
