using Ludarium.Api;
using Ludarium.Application;
using Ludarium.Domain;
using Microsoft.AspNetCore.Http;

namespace Ludarium.E2E;

/// <summary>The HTTP status codes of the scan pause, resume and cancel endpoints.</summary>
public sealed class ScanControlEndpointTests
{
    private static ScanRun Scan(ScanState state) =>
        new(Guid.NewGuid(), Guid.NewGuid(), ScanMode.Deep, state, state.ToString(), 0, null, 0, null, null, false, DateTimeOffset.UtcNow);

    [Theory]
    [InlineData(ScanControl.Pause)]
    [InlineData(ScanControl.Resume)]
    [InlineData(ScanControl.Cancel)]
    public void AnAppliedControlIsAcceptedAnUnknownScanIsNotFoundAndAForbiddenTransitionConflicts(ScanControl control)
    {
        var id = Guid.NewGuid();
        Assert.Equal(StatusCodes.Status202Accepted, StatusOf(ScanControlEndpoint.ToResult(id, control,
            new(ScanControlOutcome.Applied, Scan(ScanState.Paused)))));
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(ScanControlEndpoint.ToResult(id, control,
            new(ScanControlOutcome.NotFound, null))));
        Assert.Equal(StatusCodes.Status409Conflict, StatusOf(ScanControlEndpoint.ToResult(id, control,
            new(ScanControlOutcome.NotAllowed, Scan(ScanState.Completed)))));
    }

    [Fact]
    public void TheConflictExplainsWhichStatesAllowTheControl()
    {
        var message = ScanControlEndpoint.ConflictMessage(ScanControl.Resume, Scan(ScanState.Completed));
        Assert.Contains("completed scan cannot be resumed", message, StringComparison.Ordinal);
        Assert.Contains(nameof(ScanState.Paused), message, StringComparison.Ordinal);
    }

    private static int? StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
}
