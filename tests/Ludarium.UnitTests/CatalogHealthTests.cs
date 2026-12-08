using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.UnitTests;

public sealed class CatalogHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 20, 0, 0, TimeSpan.Zero);

    private static ProviderDescriptor Provider(string name, bool configured, string state, string? message = null) =>
        new(name.ToLowerInvariant(), name, configured, state, ["metadata"], true, "https://example.invalid", message);

    private static CatalogSource Catalog(string name, int ageDays) =>
        new(Guid.NewGuid(), name, "logiqx", "2026", null, "Imported", Now.AddDays(-ageDays), 1200);

    private static ProviderSnapshot Snapshot(string provider, DateTimeOffset expiresAt) =>
        new(Guid.NewGuid(), provider, "1", "Ready", null, new string('a', 64), Now.AddDays(-2), expiresAt, Now.AddDays(-2));

    [Fact]
    public void NothingConfiguredIsNotAnError()
    {
        var health = CatalogHealthEvaluator.Evaluate([Provider("IGDB", false, "NotConfigured")], [], [], Now);
        Assert.Equal("NotConfigured", health.State);
        Assert.Contains(health.Issues, issue => issue.Contains("No identification catalog", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadyProvidersAndAFreshCatalogAreHealthy()
    {
        var health = CatalogHealthEvaluator.Evaluate([Provider("IGDB", true, "Ready")], [Snapshot("IGDB", Now.AddDays(5))], [Catalog("No-Intro GB", 30)], Now);
        Assert.Equal("Healthy", health.State);
        Assert.Empty(health.Issues);
        Assert.Equal(30, Assert.Single(health.Catalogs).AgeDays);
    }

    [Fact]
    public void DegradedExpiredAndStaleSourcesAreNamed()
    {
        var health = CatalogHealthEvaluator.Evaluate(
            [Provider("IGDB", true, "Degraded", "Rate limited."), Provider("RAWG", true, "Ready"), Provider("MobyGames", false, "NotConfigured")],
            [Snapshot("RAWG", Now.AddDays(-1))],
            [Catalog("Redump PS2", 400)], Now);

        Assert.Equal("Degraded", health.State);
        Assert.Equal(["IGDB is degraded: Rate limited.", "RAWG data expired on 2026-10-21; refresh game information.",
            "Redump PS2 was imported 400 days ago; a newer release may identify more files."], health.Issues);
        Assert.True(health.Providers.Single(provider => provider.Name == "RAWG").Expired);
    }

    [Fact]
    public void EveryConfiguredProviderOfflineIsOffline()
    {
        var health = CatalogHealthEvaluator.Evaluate([Provider("IGDB", true, "Offline"), Provider("RAWG", true, "Offline", "DNS failure")], [], [Catalog("No-Intro", 1)], Now);
        Assert.Equal("Offline", health.State);
        Assert.Contains("RAWG is unreachable: DNS failure.", health.Issues);
    }
}
