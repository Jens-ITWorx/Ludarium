using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Api;

/// <summary>
/// The pause, resume and cancel endpoints. The store applies a control only when the scan's current
/// state allows it, in one atomic step, so a request racing the worker never reopens a finished scan.
/// </summary>
public static class ScanControlEndpoint
{
    public static async Task<IResult> ApplyAsync(ILudariumStore store, Guid scanId, ScanControl control, CancellationToken cancellationToken)
    {
        var result = await store.ControlScanAsync(scanId, control, cancellationToken);
        return ToResult(scanId, control, result);
    }

    /// <summary>202 with the updated scan, 404 for an unknown scan, 409 when its state does not allow the control.</summary>
    public static IResult ToResult(Guid scanId, ScanControl control, ScanControlResult result) =>
        result.Outcome switch
        {
            ScanControlOutcome.Applied => Results.Accepted($"/api/v1/scans/{scanId}", result.Scan),
            ScanControlOutcome.NotFound => ApiProblem.NotFound($"Scan {scanId} does not exist."),
            _ => ApiProblem.Conflict(ConflictMessage(control, result.Scan),
                extensions: new Dictionary<string, object?> { ["state"] = result.Scan?.State.ToString() })
        };

    public static string ConflictMessage(ScanControl control, ScanRun? scan)
    {
        var verb = control switch
        {
            ScanControl.Pause => "paused",
            ScanControl.Resume => "resumed",
            _ => "cancelled"
        };
        var allowed = string.Join(", ", ScanRuns.AllowedSourceStates(control));
        return scan is null
            ? $"The scan cannot be {verb} now."
            : $"A {scan.State.ToString().ToLowerInvariant()} scan cannot be {verb}; only scans that are {allowed} can.";
    }
}
