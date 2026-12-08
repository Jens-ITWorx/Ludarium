using Ludarium.Application;

namespace Ludarium.UnitTests;

public sealed class CatalogVisibilityTests
{
    [Theory]
    [InlineData("Steam")]
    [InlineData("FMT-v23.2")]
    [InlineData("Frosty Mod Tool 1.0")]
    [InlineData("Game DLC Unlocker")]
    public void SupportTitlesAreExcluded(string title) => Assert.False(CatalogVisibility.IsVisibleTitle(title));

    [Theory]
    [InlineData("SteamWorld Dig")]
    [InlineData("Frostpunk")]
    [InlineData("A regular game")]
    public void RealGamesRemainVisible(string title) => Assert.True(CatalogVisibility.IsVisibleTitle(title));
}
