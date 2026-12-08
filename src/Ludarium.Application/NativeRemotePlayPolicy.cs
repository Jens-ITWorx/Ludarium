namespace Ludarium.Application;

/// <summary>Why a native remote player can or cannot start an exact linked title.</summary>
/// <remarks>
/// One shared vocabulary across every native player. A player that cannot reach a state simply never
/// returns it, which keeps the UI, the playability workspace and the API contract identical no matter
/// which sidecar answers.
/// </remarks>
public enum NativeRemotePlayState
{
    Available,
    UnsupportedPlatform,
    RuntimeUnavailable,
    MissingKeys,
    MissingGame,
    MissingBaseGame,
    SourceNotReadOnly,
    AmbiguousMapping
}

/// <summary>The evaluated readiness of one game in one native remote player.</summary>
public sealed record NativeRemotePlayCapability(
    Guid GameId,
    bool Available,
    NativeRemotePlayState State,
    string Message,
    string Emulator,
    bool DesktopRecommended,
    DateTimeOffset CheckedAt,
    bool AutomaticRestore = false,
    string? Platform = null,
    string? Player = null,
    bool SupportsSavestates = false);

public static class NativeRemotePlayPolicy
{
    /// <summary>A path Ludarium is willing to hand to a sidecar: relative, bounded and non-escaping.</summary>
    public static bool IsSafeRelativePath(string? path) => !string.IsNullOrWhiteSpace(path) &&
        !Path.IsPathRooted(path) && !path.Contains(':') && !path.Contains('\0') &&
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).All(part => part is not "." and not "..");

    /// <summary>
    /// Rebase a scan-derived source path onto the sidecar's own read-only mount.
    /// The prefix is operator-configured and must match exactly, so a game outside the configured
    /// catalog can never be addressed through the runtime.
    /// </summary>
    public static string ToRuntimePath(string relativePath, string catalogPrefix, IReadOnlySet<string> extensions,
        string? platformDirectory = null)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var prefix = catalogPrefix.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(prefix) || !normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected game is outside the configured catalog prefix.");
        var suffix = normalized[(prefix.Length + 1)..];
        if (!IsSafeRelativePath(suffix) || !extensions.Contains(Path.GetExtension(suffix)))
            throw new InvalidOperationException("The selected game path is unsafe or unsupported.");
        return platformDirectory is null ? suffix : $"{platformDirectory.ToLowerInvariant()}/{suffix}";
    }

    public static NativeRemotePlayCapability Unavailable(NativeRemotePlayer player, Guid gameId,
        NativeRemotePlayState state, string message, DateTimeOffset checkedAt, string? platform = null) =>
        new(gameId, false, state, message, player.Emulator, true, checkedAt, false, platform, player.Key,
            player.SupportsSavestates);

    public static NativeRemotePlayCapability Available(NativeRemotePlayer player, Guid gameId, string message,
        DateTimeOffset checkedAt, string? platform, bool automaticRestore) =>
        new(gameId, true, NativeRemotePlayState.Available, message, player.Emulator, true, checkedAt,
            automaticRestore, platform, player.Key, player.SupportsSavestates);
}
