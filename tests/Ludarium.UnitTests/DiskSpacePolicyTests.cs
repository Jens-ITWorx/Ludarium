using Ludarium.Application;

namespace Ludarium.UnitTests;

public sealed class DiskSpacePolicyTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(100, DiskSpacePolicy.Ok)]
    [InlineData(20, DiskSpacePolicy.Ok)]
    [InlineData(19, DiskSpacePolicy.Low)]
    [InlineData(5, DiskSpacePolicy.Low)]
    [InlineData(4, DiskSpacePolicy.Critical)]
    [InlineData(0, DiskSpacePolicy.Critical)]
    public void FreeSpaceDecidesTheStateInAbsoluteBytes(long freeGiB, string expected)
    {
        var status = DiskSpacePolicy.Evaluate([("Database", "/db")], _ => (freeGiB * GiB, 1800 * GiB));

        Assert.Equal(expected, status.State);
        Assert.Equal(expected, Assert.Single(status.Volumes).State);
    }

    [Fact]
    public void TheWorstVolumeDecidesAndAnUnreadableOneDoesNotHideIt()
    {
        var status = DiskSpacePolicy.Evaluate([("Database", "/db"), ("Backups", "/backups"), ("Exports", "/exports")],
            path => path switch
            {
                "/db" => (100 * GiB, 200 * GiB),
                "/backups" => (2 * GiB, 200 * GiB),
                _ => null
            });

        Assert.Equal(DiskSpacePolicy.Critical, status.State);
        var unreadable = status.Volumes.Single(volume => volume.Name == "Exports");
        Assert.Equal((DiskSpacePolicy.Unknown, (long?)null), (unreadable.State, unreadable.FreeBytes));
    }

    [Fact]
    public void NothingReadableIsUnknownRatherThanHealthy()
    {
        Assert.Equal(DiskSpacePolicy.Unknown, DiskSpacePolicy.Evaluate([], _ => null).State);
        Assert.Equal(DiskSpacePolicy.Unknown, DiskSpacePolicy.Evaluate([("Database", "/db")], _ => null).State);
    }
}
