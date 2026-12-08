using System.Globalization;
using Ludarium.Domain;

namespace Ludarium.Application;

public static class ScanRuns
{
    /// <summary>States the scan worker starts or resumes after a restart. Paused and terminal scans
    /// stay where they are until an operator acts on them.</summary>
    public static readonly IReadOnlyList<ScanState> RunnableStates =
        [ScanState.Queued, ScanState.Verifying, ScanState.Discovering, ScanState.Processing, ScanState.Cancelling];

    public static bool IsRunnable(ScanState state) => RunnableStates.Contains(state);

    /// <summary>The runnable states as the ordinals stored in <c>scan_runs.data->>'state'</c>, for SQL.</summary>
    public static string RunnableStateSqlList { get; } =
        string.Join(",", RunnableStates.Select(state => "'" + ((int)state).ToString(CultureInfo.InvariantCulture) + "'"));

    /// <summary>The state and stage a scan is left in when the host stops while it runs. The record
    /// keeps a runnable state so the worker resumes it after the restart; only an operator's cancel
    /// request ends a scan as <see cref="ScanState.Cancelled"/>.</summary>
    public const string InterruptedStage = "Interrupted by shutdown; resumes after restart";

    /// <summary>The states from which an operator control may be applied.</summary>
    public static IReadOnlyList<ScanState> AllowedSourceStates(ScanControl control) => control switch
    {
        // Only a running traversal polls for a pause; pausing a queued or verifying scan would be
        // overwritten by the worker's own stage transitions.
        ScanControl.Pause => [ScanState.Discovering, ScanState.Processing],
        ScanControl.Resume => [ScanState.Paused],
        // Cancelling again is an idempotent repeat of the same request.
        ScanControl.Cancel => [ScanState.Queued, ScanState.Verifying, ScanState.Discovering, ScanState.Processing,
            ScanState.Paused, ScanState.Cancelling],
        _ => throw new ArgumentOutOfRangeException(nameof(control), control, null)
    };

    /// <summary>The state an operator control moves a scan into.</summary>
    public static (ScanState State, string Stage) Target(ScanControl control) => control switch
    {
        ScanControl.Pause => (ScanState.Paused, "Paused"),
        ScanControl.Resume => (ScanState.Discovering, "Resuming discovery"),
        ScanControl.Cancel => (ScanState.Cancelling, "Cancelling"),
        _ => throw new ArgumentOutOfRangeException(nameof(control), control, null)
    };

    /// <summary>
    /// Applies an operator control to a scan record, or returns null when the scan's current state
    /// does not allow it (a finished scan can never be paused, resumed or cancelled).
    /// </summary>
    public static ScanRun? ApplyControl(ScanRun scan, ScanControl control)
    {
        if (!AllowedSourceStates(control).Contains(scan.State)) return null;
        var (state, stage) = Target(control);
        return scan with
        {
            State = state,
            Stage = stage,
            CancellationRequested = scan.CancellationRequested || control == ScanControl.Cancel
        };
    }

    /// <summary>The allowed source states of a control as the ordinals stored in <c>scan_runs.data->>'state'</c>.</summary>
    public static string AllowedSourceStateSqlList(ScanControl control) =>
        string.Join(",", AllowedSourceStates(control).Select(state => "'" + ((int)state).ToString(CultureInfo.InvariantCulture) + "'"));
}

/// <summary>An operator request to change a scan's lifecycle.</summary>
public enum ScanControl { Pause, Resume, Cancel }

public enum ScanControlOutcome { Applied, NotFound, NotAllowed }

/// <summary>The result of an operator control; <see cref="Scan"/> is the persisted record when known.</summary>
public sealed record ScanControlResult(ScanControlOutcome Outcome, ScanRun? Scan);
