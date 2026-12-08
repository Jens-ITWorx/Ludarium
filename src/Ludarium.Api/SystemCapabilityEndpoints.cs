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

/// <summary>Server capabilities and the native remote players.</summary>
internal static class SystemCapabilityEndpoints
{
    public static void MapSystemCapabilityEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/system/capabilities", (IGameDiscoveryService discovery, IGameProviderHub providers) => Results.Ok(new
        {
            offlineCore = true,
            telemetry = false,
            sourceMutation = false,
            executableLaunch = false,
            browserPlay = new
            {
                provider = "Ludarium EmulatorJS",
                bundled = true,
                perGameDetection = true,
                sourceStreaming = true,
                explicitActionRequired = true,
                releaseQualified = BrowserPlayPolicy.DescribePlatforms().Where(platform => platform.ReleaseQualified)
                    .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.Extensions.Order().ToArray() }),
                bundledNotReleaseQualified = BrowserPlayPolicy.DescribePlatforms().Where(platform => !platform.ReleaseQualified)
                    .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.Extensions.Order().ToArray() }),
                // Container formats Ludarium can deliver but has not proven in the real core. They are named
                // so the interface can explain them exactly, and they stay unavailable until a fixture passes.
                deliverableNotReleaseQualified = BrowserPlayPolicy.DescribePlatforms()
                    .Where(platform => platform.CandidateExtensions is { Count: > 0 })
                    .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.CandidateExtensions!.Order().ToArray() })
            },
            collections = true,
            smartCollections = true,
            tags = true,
            personalGameState = true,
            gameRelationships = true,
            richMedia = new { externalHttps = true, appOwnedUploads = true, sourceLibraryMutation = false },
            gameDataVault = new { saves = true, saveStates = true, immutableRevisions = true, automaticBrowserRestore = EndpointHelpers.AutomaticBrowserRestoreCores, nativeRemotePlayerCapture = NativeRemotePlayerRegistry.All.Select(player => player.Key).ToArray(), maximumUploadBytes = GameDataVaultFileStore.MaximumBytes, sourceLibrarySync = false },
            cheats = new
            {
                automaticExactTitleMatching = true,
                provider = GameCheatCatalog.Source,
                version = GameCheatCatalog.Version,
                license = "CC-BY-SA-4.0",
                browserPlatforms = GameCheatCatalog.BrowserPlatforms,
                activationRequiresPlayerAction = true,
                nativeRemotePlayers = false
            },
            achievements = providers.DescribeProviders().Any(provider => provider.Capabilities.Contains("achievements")),
            metadataProviders = providers.DescribeProviders(),
            wishlist = new
            {
                onlineDiscovery = discovery.Configured,
                discoveryProvider = discovery.Configured ? "RAWG" : null,
                manualPriceTracking = true,
                automaticRetailPrices = false,
                localArtworkUpload = true,
                scanReconciliation = true
            },
            formats = new[]
            {
                new { id="ines", level="header-mapper-layout", supported=true, version="2" }, new { id="snes", level="checksum-header-metadata", supported=true, version="1" },
                new { id="gb-gbc", level="logo-header-metadata", supported=true, version="1" }, new { id="gba", level="logo-header-metadata", supported=true, version="2" },
                new { id="nds", level="logo-header-metadata", supported=true, version="1" }, new { id="n64", level="byte-order-header-metadata", supported=true, version="1" },
                new { id="sega-cartridge", level="header-metadata", supported=true, version="1" },
                new { id="cue", level="references", supported=true, version="1" }, new { id="m3u", level="ordered-references", supported=true, version="1" },
                new { id="iso9660-playstation", level="root-directory-system-config", supported=true, version="1" },
                new { id="psp-cso", level="container-signature", supported=true, version="1" },
                new { id="switch-xci-pfs0", level="container-signature", supported=true, version="1" },
                new { id="pe", level="headers-architecture-version-resources", supported=true, version="2" }, new { id="msi", level="summary-property-media-file-relations", supported=true, version="2" },
                new { id="zip", level="bounded-central-directory", supported=true, version="1" },
                new { id="7z", level="bounded-header-enumeration", supported=true, version="1" }
            }
        }));
        api.MapGet("/system/emulators", (NativeRemotePlayerRuntimes runtimes) => EmulatorInventory.All.Select(component =>
            new InstalledEmulator(component.Key, component.Name, component.Version, component.Source, component.Platforms, component.Sidecar,
                !component.Sidecar || runtimes.All.Any(runtime => runtime.Player.Key == component.PlayerKey && runtime.Configured))).ToArray());
        api.MapGet("/system/emulator-updates", (EmulatorUpdateStore updates) => updates.Read());
        api.MapPost("/system/emulators/{key}/update-request", (string key, EmulatorUpdateStore updates, TimeProvider clock) =>
        {
            if (!EmulatorUpdatePolicy.CanRequest(key))
                return Results.Problem(title: "Unknown emulator", detail: "There is no emulator with this name.", statusCode: 404);
            var overview = updates.Read();
            if (!overview.Configured)
                return Results.Problem(title: "The emulator updater is not set up",
                    detail: "Updates are prepared by the updater beside Ludarium, which is not running here.", statusCode: 409);
            if (!overview.PullRequests)
                return Results.Problem(title: "The updater cannot open pull requests",
                    detail: "Give the updater its Gitea token and address; until then it only reports new versions.", statusCode: 409);
            updates.Request(key, clock.GetUtcNow());
            return Results.Accepted(value: updates.Read().Components.GetValueOrDefault(key));
        });
        api.MapGet("/system/remote-players", async (IFirmwareStore firmware, SwitchRuntimeProvisioner switchRuntime,
            NativeRemotePlayerRuntimes runtimes, CancellationToken ct) =>
        {
            var players = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var runtime in runtimes.All)
            {
                var player = runtime.Player;
                // The Switch-family players additionally need operator-supplied keys and a provisioned
                // key root before they can start anything (ADR 0099).
                var keyed = player.Key is "switch" or "switch2";
                var keyPlatform = player.Platforms[0];
                var prodKeys = keyed ? await firmware.GetSelectedFirmwareAssetAsync(keyPlatform, "prod-keys", ct) : null;
                var titleKeys = keyed ? await firmware.GetSelectedFirmwareAssetAsync(keyPlatform, "title-keys", ct) : null;
                var provisioned = !keyed || switchRuntime.ConfiguredFor(keyPlatform);
                var keysReady = !keyed || prodKeys is not null;
                var status = runtime.Configured && provisioned
                    ? await runtime.Control.GetStatusAsync(ct)
                    : new NativeRemotePlayerRuntimeStatus(false, false, null);
                players[player.Key] = new
                {
                    key = player.Key,
                    configured = runtime.Configured && provisioned,
                    reachable = status.Reachable,
                    running = status.Running,
                    url = runtime.Proxy.ExternalPlayer?.ToString(),
                    emulator = player.Emulator,
                    platforms = player.Platforms,
                    sourceLibraryReadOnly = true,
                    exactGameLaunch = runtime.Control.Configured,
                    embeddedAvailable = runtime.Configured && provisioned,
                    supportsSavestates = player.SupportsSavestates,
                    automaticRestore = status.Reachable && status.SaveDataSupported,
                    saveMode = player.SaveMode,
                    prodKeysConfigured = keyed ? prodKeys is not null : (bool?)null,
                    titleKeysConfigured = keyed ? titleKeys is not null : (bool?)null,
                    message = !runtime.Proxy.Configured || !provisioned
                        ? $"Enable the optional isolated {player.Emulator} deployment profile for {string.Join(" and ", player.Platforms)} remote play."
                        : !keysReady
                            ? $"Upload your own {(player.Key == "switch2" ? "Switch 2 " : "")}prod.keys in Settings before opening the isolated {player.Emulator} player."
                            : !runtime.Control.Configured
                                ? $"The embedded player is ready, but exact-title control is not configured. Complete the deterministic {player.Emulator} runtime gate."
                                : !status.Reachable
                                    ? $"The isolated {player.Emulator} runtime is configured but is not answering its control endpoint."
                                    : $"Linked titles launch directly in isolated {player.Emulator}; native saves persist in app-owned storage."
                };
            }
            return Results.Ok(players);
        });
    }
}
