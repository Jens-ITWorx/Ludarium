using Ludarium.Domain;

namespace Ludarium.Application;

/// <summary>One metadata provider as the health card shows it.</summary>
public sealed record ProviderHealth(string Id, string Name, bool Configured, string State, DateTimeOffset? LastSuccessfulSyncAt,
    DateTimeOffset? ExpiresAt, bool Expired, string? Message);

/// <summary>One identification catalog (DAT) as the health card shows it.</summary>
public sealed record CatalogSourceHealth(string Name, string Format, string Version, int Entries, DateTimeOffset ImportedAt, int AgeDays);

/// <summary>
/// The state of the optional online providers and offline identification catalogs.
/// </summary>
/// <param name="State"><c>Healthy</c>, <c>Degraded</c>, <c>Offline</c> or <c>NotConfigured</c>.</param>
/// <param name="Issues">What an operator can act on, most important first.</param>
public sealed record CatalogHealth(string State, IReadOnlyList<ProviderHealth> Providers, IReadOnlyList<CatalogSourceHealth> Catalogs,
    IReadOnlyList<string> Issues);

/// <summary>The catalog health as <c>/system/health</c> summarises it.</summary>
public sealed record CatalogHealthSummary(string State, int Issues);

/// <summary>
/// Derives one health state from provider descriptors, their last snapshots and the imported catalogs.
/// The offline core never depends on any of them; the state only says what metadata and matching can do.
/// </summary>
public static class CatalogHealthEvaluator
{
    /// <summary>A catalog older than this is reported as stale; DAT sets are revised several times a year.</summary>
    public const int StaleCatalogDays = 365;

    public static CatalogHealth Evaluate(IReadOnlyList<ProviderDescriptor> descriptors, IReadOnlyList<ProviderSnapshot> snapshots,
        IReadOnlyList<CatalogSource> catalogs, DateTimeOffset now)
    {
        var providers = descriptors.Select(descriptor =>
        {
            var snapshot = snapshots.Where(item => item.Provider.Equals(descriptor.Name, StringComparison.OrdinalIgnoreCase) ||
                    item.Provider.Equals(descriptor.Id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.RetrievedAt).FirstOrDefault();
            var expired = snapshot is not null && snapshot.ExpiresAt <= now;
            return new ProviderHealth(descriptor.Id, descriptor.Name, descriptor.Configured, descriptor.State,
                descriptor.LastSuccessfulSyncAt ?? snapshot?.LastSuccessfulSyncAt, snapshot?.ExpiresAt, expired,
                descriptor.Message ?? snapshot?.Error);
        }).OrderBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var sources = catalogs.Select(catalog => new CatalogSourceHealth(catalog.Name, catalog.Format, catalog.Version, catalog.EntryCount,
            catalog.ImportedAt, Math.Max(0, (int)(now - catalog.ImportedAt).TotalDays))).OrderBy(catalog => catalog.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        var issues = new List<string>();
        foreach (var provider in providers.Where(provider => provider.Configured))
        {
            if (provider.State == "Offline") issues.Add($"{provider.Name} is unreachable{Detail(provider.Message)}");
            else if (provider.State == "Degraded") issues.Add($"{provider.Name} is degraded{Detail(provider.Message)}");
            else if (provider.Expired) issues.Add($"{provider.Name} data expired on {provider.ExpiresAt:yyyy-MM-dd}; refresh game information.");
        }
        if (sources.Length == 0) issues.Add("No identification catalog is imported, so files cannot be matched against DAT sets.");
        foreach (var catalog in sources.Where(catalog => catalog.AgeDays > StaleCatalogDays))
            issues.Add($"{catalog.Name} was imported {catalog.AgeDays} days ago; a newer release may identify more files.");

        var configured = providers.Where(provider => provider.Configured).ToArray();
        var state = configured.Length == 0 && sources.Length == 0 ? "NotConfigured"
            : configured.Length > 0 && configured.All(provider => provider.State == "Offline") ? "Offline"
            : issues.Count > 0 ? "Degraded"
            : "Healthy";
        return new(state, providers, sources, issues);
    }

    private static string Detail(string? message) => string.IsNullOrWhiteSpace(message) ? "." : $": {message.Trim().TrimEnd('.')}.";
}
