using Ludarium.Application;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ludarium.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddLudariumInfrastructure(this IServiceCollection services, string connectionString, string? exportRoot = null)
    {
        var database = new NpgsqlConnectionStringBuilder(connectionString)
        {
            // Each pooled connection is a PostgreSQL process with its own memory. Fifty stayed open at rest
            // on production after bursts of cover requests; requests beyond 32 wait their turn, and an idle
            // connection is returned after a minute instead of five (ADR 0094).
            MaxPoolSize = 32,
            ConnectionIdleLifetime = 60,
            Timeout = 15,
            CommandTimeout = 120
        };
        services.AddSingleton(NpgsqlDataSource.Create(database.ConnectionString));
        services.AddSingleton<PostgresStore>();
        services.AddSingleton<ILudariumStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<ICatalogStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<ILibraryExperienceStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IGameDataVaultStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IBrowserPlayStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IFirmwareStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IEmulatorSettingsStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IGameMergeStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IAdminAuthStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton<IRomOrganisationStore>(provider => provider.GetRequiredService<PostgresStore>());
        services.AddSingleton(provider => new RomOrganisationPlanner(provider.GetRequiredService<IRomOrganisationStore>()));
        services.AddSingleton(provider => new AdminAuthService(provider.GetRequiredService<IAdminAuthStore>(), TimeProvider.System));
        services.AddSingleton<IReadOnlyLibraryFileSystem, ReadOnlyLibraryFileSystem>();
        services.AddSingleton<IScanCoordinator, ScanCoordinator>();
        services.AddSingleton<ICatalogImporter, LogiqxCatalogImporter>();
        services.AddSingleton<ISnapshotComparer, SnapshotComparer>();
        services.AddSingleton<ISupportBundleService>(provider => new SupportBundleService(provider.GetRequiredService<ILudariumStore>(), exportRoot ?? Path.Combine(AppContext.BaseDirectory, "exports")));
        services.AddSingleton<IInventoryExportService>(provider => new InventoryExportService(provider.GetRequiredService<ILudariumStore>(), exportRoot ?? Path.Combine(AppContext.BaseDirectory, "exports")));
        services.AddSingleton<IGameCatalogExportService>(provider => new GameCatalogExportService(
            provider.GetRequiredService<ILudariumStore>(), provider.GetRequiredService<ILibraryExperienceStore>(),
            exportRoot ?? Path.Combine(AppContext.BaseDirectory, "exports")));
        services.AddSingleton(new GameArtworkStore(Path.Combine(AppContext.BaseDirectory, "cache", "artwork")));
        services.AddSingleton(new GameMediaStore(Path.Combine(AppContext.BaseDirectory, "cache", "media")));
        services.AddSingleton(new GameDataVaultFileStore(Path.Combine(AppContext.BaseDirectory, "cache", "game-data")));
        services.AddSingleton(new FirmwareVaultFileStore(Environment.GetEnvironmentVariable("LUDARIUM_FIRMWARE_ROOT")
            ?? Path.Combine(AppContext.BaseDirectory, "data", "firmware")));
        services.AddSingleton(new GameCheatCatalog(Path.Combine(AppContext.BaseDirectory, "cache", "cheats")));
        services.AddSingleton(new SwitchRuntimeProvisioner(Environment.GetEnvironmentVariable("LUDARIUM_SWITCH_KEYS_ROOT"),
            Environment.GetEnvironmentVariable("LUDARIUM_SWITCH2_KEYS_ROOT")));
        services.AddSingleton<GameArtworkEnricher>();
        services.AddSingleton<IGameMetadataProvider>(new IgdbMetadataProvider(CreateProviderClient(),
            Environment.GetEnvironmentVariable("IGDB_CLIENT_ID"), Environment.GetEnvironmentVariable("IGDB_CLIENT_SECRET")));
        services.AddSingleton<IGameMetadataProvider>(new MobyGamesMetadataProvider(CreateProviderClient(),
            Environment.GetEnvironmentVariable("MOBYGAMES_API_KEY")));
        services.AddSingleton<IGameMetadataProvider>(new ScreenScraperMetadataProvider(CreateProviderClient(),
            Environment.GetEnvironmentVariable("SCREENSCRAPER_DEVID"), Environment.GetEnvironmentVariable("SCREENSCRAPER_DEVPASSWORD"),
            Environment.GetEnvironmentVariable("SCREENSCRAPER_SOFTNAME"), Environment.GetEnvironmentVariable("SCREENSCRAPER_USER"),
            Environment.GetEnvironmentVariable("SCREENSCRAPER_PASSWORD")));
        services.AddSingleton<IGameMetadataProvider>(new RetroAchievementsMetadataProvider(CreateProviderClient(),
            Environment.GetEnvironmentVariable("RETROACHIEVEMENTS_API_KEY"), Environment.GetEnvironmentVariable("RETROACHIEVEMENTS_USERNAME")));
        services.AddSingleton<IGameProviderHub, GameProviderHub>();
        services.AddSingleton<IBrowserPlayService>(provider => new NativeBrowserPlayService(
            provider.GetRequiredService<IBrowserPlayStore>(), provider.GetRequiredService<ILudariumStore>(),
            provider.GetRequiredService<IReadOnlyLibraryFileSystem>(),
            File.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot", "emulatorjs", "data", "loader.js")),
            int.TryParse(Environment.GetEnvironmentVariable("BROWSERPLAY_MAX_SESSIONS"), out var maxSessions) ? maxSessions : 2,
            provider.GetRequiredService<IFirmwareStore>(), provider.GetRequiredService<FirmwareVaultFileStore>()));
        services.AddSingleton<GameMetadataEnricher>();
        services.AddSingleton<IGameDiscoveryService>(new RawgGameDiscoveryService(OutboundHttp.CreateClient(TimeSpan.FromSeconds(12)), Environment.GetEnvironmentVariable("RAWG_API_KEY")));
        return services;
    }

    // Provider APIs are public internet services: no private-network destinations, no redirects.
    private static HttpClient CreateProviderClient() => OutboundHttp.CreateClient(TimeSpan.FromSeconds(20));
}
