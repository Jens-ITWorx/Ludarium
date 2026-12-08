using System.Reflection;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;

namespace Ludarium.IntegrationTests;

public sealed class GameArtworkEnricherTests
{
    [Theory]
    [InlineData("Super Mario Bros Wonders Switch 2 Edition NUP Base Game", "switch2", "245032-")]
    [InlineData("Yoshi and the Mysterious Book Switch 2 NUP Base Game", "switch2", "244143-")]
    [InlineData("CUSA00917 - Uncharted 4 A Thief’s End", "ps4", "36565-")]
    [InlineData("CUSA03041 - Red Dead Redemption 2", "ps4", "54382-")]
    [InlineData("CUSA03522 - Call of Duty Modern Warfare Remastered", "ps4", "106672-")]
    [InlineData("CUSA05486 - Skyrim", "ps4", "52191-")]
    public void CatalogPackageTitlesResolveToTheVerifiedRetailPage(string title, string platform, string product)
    {
        var source = Assert.IsType<RetailArtworkSource>(GameArtworkEnricher.FindCuratedRetailArtwork(title, platform));
        Assert.StartsWith("https://www.wog.ch/en/index.cfm/details/product/" + product, source.ExternalId);
        Assert.Equal("WorldOfGames", source.Provider);
        Assert.Null(GameArtworkEnricher.FindCuratedRetailArtwork(title, platform == "switch2" ? "switch" : "ps5"));
    }

    [Theory]
    [InlineData("Asterix and Obelix Slap Them All")]
    [InlineData("Call of Duty - Black Ops 6")]
    [InlineData("Destroy All Humans 2")]
    [InlineData("Evil Genius 2 World Domination")]
    [InlineData("Life is Strange Reunion Deluxe Edition v1 003 000")]
    [InlineData("Life is Strange Reunion Deluxe Edition v1 003 000 PS5-UNLiMiTED")]
    [InlineData("PRAGMATA")]
    [InlineData("RollerCoaster Tycoon Adventures Deluxe")]
    [InlineData("Two Point Museum")]
    public void ProductionPs5TitlesHaveProvenanceBackedRetailFallbacks(string title)
    {
        var source = Assert.IsType<RetailArtworkSource>(GameArtworkEnricher.FindCuratedRetailArtwork(title, "ps5"));
        Assert.Equal("WorldOfGames", source.Provider);
        Assert.Equal("curated-retailer-platform-box-front", source.MatchMethod);
        Assert.StartsWith("https://www.wog.ch/en/index.cfm/details/product/", source.ExternalId);
    }

    [Fact]
    public void CuratedFallbackDoesNotCrossPlatformBoundaries() =>
        Assert.Null(GameArtworkEnricher.FindCuratedRetailArtwork("PRAGMATA", "windows"));

    [Fact]
    public void PsxSerialFallbackRetainsItsArchivalProvenance()
    {
        var source = Assert.IsType<RetailArtworkSource>(GameArtworkEnricher.FindCuratedRetailArtwork("Disney's A Bug's Life", "psx"));
        Assert.Equal("PSXDataCenter", source.Provider);
        Assert.Equal("curated-serial-platform-box-front", source.MatchMethod);
        Assert.EndsWith("SCUS-94288.html", source.ExternalId);
    }

    [Fact]
    public void DigitalOnlyWindowsReleaseIsExplicitlyNotClaimedAsRetail()
    {
        var source = Assert.IsType<RetailArtworkSource>(GameArtworkEnricher.FindCuratedRetailArtwork("Movies Tycoon", "windows"));
        Assert.Equal("SteamDigital", source.Provider);
        Assert.Equal("verified-digital-only-storefront-front", source.MatchMethod);
    }

    [Theory]
    [InlineData("LaunchBox", ArtworkVerificationStatus.ManuallyVerified)]
    [InlineData("Uploaded", ArtworkVerificationStatus.ManuallyVerified)]
    [InlineData("Uploaded", ArtworkVerificationStatus.NeedsReview)]
    public async Task EnrichmentNeverRescoresOrReplacesAnOperatorsCover(string source, ArtworkVerificationStatus status)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ludarium-artwork-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var game = new Game(Guid.NewGuid(), "Operator Cover Fixture", DateTimeOffset.UtcNow);
            // The platform has no provider mapping, so the enricher can never reach the network here.
            var release = new Release(Guid.NewGuid(), game.Id, game.Title, "synthetic-console", null, null, DateTimeOffset.UtcNow);
            var chosen = new GameArtwork(Guid.NewGuid(), game.Id, ArtworkRole.BoxFront, status, source, source, null,
                "operator-selection", Confidence.High, 600, 900, 0.6667m, 1234, new string('e', 64), 40m,
                DateTimeOffset.UtcNow, Selected: true, Platform: "synthetic-console");
            var store = DispatchProxy.Create<ILudariumStore, RecordingArtworkStore>();
            var recorder = (RecordingArtworkStore)(object)store;
            recorder.Selected = chosen;
            var enricher = new GameArtworkEnricher(new GameArtworkStore(directory), store);

            var result = await enricher.EnrichAsync([game], [release], CancellationToken.None);

            Assert.Equal(1, result.AlreadyAvailable);
            Assert.Equal([nameof(ILudariumStore.GetSelectedGameArtworkAsync)], recorder.Calls);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void OnlyManualVerificationOrAnUploadCountsAsAnOperatorDecision()
    {
        var artwork = new GameArtwork(Guid.NewGuid(), Guid.NewGuid(), ArtworkRole.BoxFront,
            ArtworkVerificationStatus.AutomaticallyVerified, "LaunchBox", "LaunchBox", null, "provider-title-platform-box-front",
            Confidence.High, 600, 900, 0.6667m, 1234, new string('f', 64), 95m, DateTimeOffset.UtcNow);
        Assert.False(GameArtworkEnricher.IsOperatorDecision(null));
        Assert.False(GameArtworkEnricher.IsOperatorDecision(artwork));
        Assert.False(GameArtworkEnricher.IsOperatorDecision(artwork with { VerificationStatus = ArtworkVerificationStatus.NeedsReview }));
        Assert.True(GameArtworkEnricher.IsOperatorDecision(artwork with { VerificationStatus = ArtworkVerificationStatus.ManuallyVerified }));
        Assert.True(GameArtworkEnricher.IsOperatorDecision(artwork with { Source = "Uploaded" }));
    }

    /// <summary>Answers the selected-cover lookup and fails every write, recording each call.</summary>
    public class RecordingArtworkStore : DispatchProxy
    {
        public GameArtwork? Selected { get; set; }
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod?.Name ?? string.Empty);
            return targetMethod?.Name switch
            {
                nameof(ILudariumStore.GetSelectedGameArtworkAsync) => Task.FromResult(Selected),
                _ => throw new NotSupportedException(targetMethod?.Name)
            };
        }
    }
}
