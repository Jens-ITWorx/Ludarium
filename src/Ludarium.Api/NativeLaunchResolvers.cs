using Ludarium.Application;
using Ludarium.Infrastructure;

namespace Ludarium.Api;

/// <summary>The exact title a native player may start, or the reason it may not.</summary>
public sealed record NativeLaunchResolution(string? RuntimePath, string? Platform,
    string? RejectTitle = null, string? RejectDetail = null, int RejectStatus = 409)
{
    public bool Rejected => RuntimePath is null;
}

/// <summary>
/// Per-player rules for turning a game id into one exact runtime path.
/// </summary>
/// <remarks>
/// Everything a native player shares — configuration, sessions, cookies, proxying, control,
/// error mapping — lives in <see cref="NativeRemotePlayerRuntime"/>. What genuinely differs is
/// which linked file may start and which prerequisites apply, and only that belongs here.
/// </remarks>
public interface INativeLaunchResolver
{
    string Key { get; }

    Task<NativeRemotePlayCapability> EvaluateAsync(Guid gameId, bool runtimeReady, bool automaticRestore,
        DateTimeOffset checkedAt, CancellationToken ct);

    Task<NativeLaunchResolution> ResolveAsync(Guid gameId, NativeRemotePlayerControlClient control,
        CancellationToken ct);
}

public sealed class SwitchLaunchResolver(
    ILudariumStore store,
    IBrowserPlayStore browserPlayStore,
    IFirmwareStore firmware,
    SwitchRuntimeProvisioner provisioner) : INativeLaunchResolver
{
    public string Key => NativeRemotePlayerRegistry.Switch.Key;

    /// <summary>The Switch runtime also needs operator-supplied keys before it is usable at all.</summary>
    public bool RuntimeProvisioned => provisioner.Configured;

    public async Task<NativeRemotePlayCapability> EvaluateAsync(Guid gameId, bool runtimeReady,
        bool automaticRestore, DateTimeOffset checkedAt, CancellationToken ct)
    {
        var isSwitchGame = await IsSwitchGameAsync(gameId, ct);
        var candidates = isSwitchGame ? await browserPlayStore.ListSwitchLaunchCandidatesAsync(gameId, ct) : [];
        var keysReady = await ProductionKeysReadyAsync(ct);
        return SwitchLaunchPolicy.EvaluateCapability(gameId, isSwitchGame,
            runtimeReady && provisioner.Configured, keysReady, candidates, checkedAt, automaticRestore);
    }

    public async Task<NativeLaunchResolution> ResolveAsync(Guid gameId,
        NativeRemotePlayerControlClient control, CancellationToken ct)
    {
        if (!await IsSwitchGameAsync(gameId, ct))
            return new(null, null, "Unsupported platform",
                "Only a Nintendo Switch game can start an Eden session.", StatusCodes.Status400BadRequest);
        if (!await ProductionKeysReadyAsync(ct))
            return new(null, "switch", "Switch production keys required",
                "Upload and select your own prod.keys in Settings.", StatusCodes.Status409Conflict);
        var baseGame = SwitchLaunchPolicy.SelectBaseGame(
            await browserPlayStore.ListSwitchLaunchCandidatesAsync(gameId, ct));
        if (baseGame is null)
            return new(null, "switch", "Exact Switch base game is ambiguous",
                "Ludarium could not identify one unique read-only base XCI/NSP. Review the game's linked Switch files.",
                StatusCodes.Status409Conflict);
        return new(SwitchLaunchPolicy.ToRuntimePath(baseGame.RelativePath, control.CatalogPrefix("switch")), "switch");
    }

    private async Task<bool> IsSwitchGameAsync(Guid gameId, CancellationToken ct) =>
        (await store.ListReleasesAsync(gameId, ct))
        .Any(release => string.Equals(release.Platform, "switch", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> ProductionKeysReadyAsync(CancellationToken ct) =>
        await firmware.GetSelectedFirmwareAssetAsync("switch", "prod-keys", ct) is not null;
}

public sealed class DolphinLaunchResolver(ILudariumStore store, IBrowserPlayStore browserPlayStore)
    : INativeLaunchResolver
{
    public string Key => NativeRemotePlayerRegistry.Dolphin.Key;

    public async Task<NativeRemotePlayCapability> EvaluateAsync(Guid gameId, bool runtimeReady,
        bool automaticRestore, DateTimeOffset checkedAt, CancellationToken ct)
    {
        var platform = await ResolvePlatformAsync(gameId, ct);
        var candidates = platform is null ? []
            : await browserPlayStore.ListDolphinLaunchCandidatesAsync(gameId, platform, ct);
        return DolphinLaunchPolicy.EvaluateCapability(gameId, platform, runtimeReady, candidates,
            checkedAt, automaticRestore);
    }

    public async Task<NativeLaunchResolution> ResolveAsync(Guid gameId,
        NativeRemotePlayerControlClient control, CancellationToken ct)
    {
        var platform = await ResolvePlatformAsync(gameId, ct);
        if (platform is null)
            return new(null, null, "Unsupported platform",
                "Only a GameCube or Wii game can start a Dolphin session.", StatusCodes.Status400BadRequest);
        var selected = DolphinLaunchPolicy.SelectGame(
            await browserPlayStore.ListDolphinLaunchCandidatesAsync(gameId, platform, ct));
        if (selected is null)
            return new(null, platform, "Exact Dolphin game is ambiguous",
                "Ludarium could not identify one unique read-only compatible image.", StatusCodes.Status409Conflict);
        return new(DolphinLaunchPolicy.ToRuntimePath(platform, selected.RelativePath, control.CatalogPrefix(platform)),
            platform);
    }

    private async Task<string?> ResolvePlatformAsync(Guid gameId, CancellationToken ct)
    {
        var platforms = (await store.ListReleasesAsync(gameId, ct)).Select(release => release.Platform);
        var resolved = NativeRemotePlayerRegistry.ResolvePlatform(platforms);
        return NativeRemotePlayerRegistry.Dolphin.Owns(resolved) ? resolved : null;
    }
}

public sealed class NativeLaunchResolvers(IEnumerable<INativeLaunchResolver> resolvers)
{
    private readonly Dictionary<string, INativeLaunchResolver> byKey =
        resolvers.ToDictionary(resolver => resolver.Key, StringComparer.OrdinalIgnoreCase);

    public INativeLaunchResolver this[string key] => byKey.TryGetValue(key, out var resolver)
        ? resolver
        : throw new KeyNotFoundException($"No native launch resolver is registered for '{key}'.");
}
