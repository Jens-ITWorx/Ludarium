using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Ludarium.Api;
using Yarp.ReverseProxy.Forwarder;

namespace Ludarium.Api;

/// <summary>Values and projections shared by more than one route group.</summary>
internal static class EndpointHelpers
{
    internal static IReadOnlyList<string> AutomaticBrowserRestoreCores => BrowserGameDataPolicy.AutomaticRestoreCores;

    internal static object FirmwareDto(FirmwareAsset asset) => new
    {
        asset.Id,
        asset.Platform,
        asset.Slot,
        asset.Kind,
        asset.FileName,
        asset.Length,
        sha256Prefix = asset.Sha256[..12],
        asset.Selected,
        asset.CreatedAt,
        asset.UpdatedAt,
        asset.Version
    };

    internal static async Task<CatalogHealth> CatalogHealthAsync(ILudariumStore store, ICatalogStore catalogs, IGameProviderHub providers, CancellationToken ct) =>
        CatalogHealthEvaluator.Evaluate(providers.DescribeProviders(), await store.ListProviderSnapshotsAsync(ct),
            await catalogs.ListCatalogSourcesAsync(ct), DateTimeOffset.UtcNow);
}
