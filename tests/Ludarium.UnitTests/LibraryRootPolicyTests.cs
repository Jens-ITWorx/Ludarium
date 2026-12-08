using Ludarium.Application;

namespace Ludarium.UnitTests;

public sealed class LibraryRootPolicyTests
{
    [Theory]
    [InlineData("/library/games")]
    [InlineData("/library/ps5/")]
    [InlineData("/library/games/./roms")]
    public void FoldersUnderTheRootAreAccepted(string path) => Assert.Null(LibraryRootPolicy.Refusal(path, "/library"));

    [Theory]
    [InlineData("/library")]
    [InlineData("/library/")]
    [InlineData("/app/data")]
    [InlineData("/var/lib/postgresql/data")]
    [InlineData("/library/../app/data")]
    [InlineData("/librarything/games")]
    [InlineData("")]
    public void EverythingElseIsRefused(string path)
    {
        var refusal = LibraryRootPolicy.Refusal(path, "/library");
        Assert.NotNull(refusal);
    }

    [Fact]
    public void WithoutAConfiguredRootNothingIsRestricted() =>
        Assert.Null(LibraryRootPolicy.Refusal("/anywhere/at/all", null));
}
