using Ludarium.Domain;

namespace Ludarium.Application;

public static class ScanProgress
{
    /// <summary>
    /// Apply a running scan's progress counters and checkpoint to the persisted record without
    /// disturbing the control fields an operator may have changed meanwhile.
    /// </summary>
    /// <remarks>
    /// Pause and cancel requests are written to the same record by the API. A progress write that
    /// replaced the whole record would silently undo such a request, so only the counters, the
    /// checkpoint and — unless the scan is paused or cancelling — the stage come from the worker.
    /// </remarks>
    public static ScanRun Merge(ScanRun persisted, ScanRun progress) => persisted with
    {
        ItemsCompleted = progress.ItemsCompleted,
        BytesCompleted = progress.BytesCompleted,
        Checkpoint = progress.Checkpoint,
        NewItems = progress.NewItems,
        ChangedItems = progress.ChangedItems,
        MovedItems = progress.MovedItems,
        DeletedItems = progress.DeletedItems,
        Stage = persisted.State is ScanState.Paused or ScanState.Cancelling || persisted.CancellationRequested
            ? persisted.Stage
            : progress.Stage,
        StartedAt = persisted.StartedAt ?? progress.StartedAt
    };
}
