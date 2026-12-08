using System.Text.RegularExpressions;

namespace Ludarium.Application;

/// <summary>
/// Selects the one unique read-only Switch base game an Eden session may launch.
/// </summary>
/// <remarks>
/// Switch is the only native player whose linked files are not interchangeable: updates and DLC
/// share a directory with the base game and cannot start on their own, so the base title identity is
/// read out of the dump name rather than inferred from the extension.
/// </remarks>
/// <summary>A console of the Switch family: the platform its games carry and the player that runs them (ADR 0099).</summary>
public sealed record SwitchFamily(string Platform, string Console, NativeRemotePlayer Player)
{
    public static SwitchFamily Switch { get; } = new("switch", "Nintendo Switch", NativeRemotePlayerRegistry.Switch);
    public static SwitchFamily Switch2 { get; } = new("switch2", "Nintendo Switch 2", NativeRemotePlayerRegistry.Switch2);
}

public static partial class SwitchLaunchPolicy
{
    public static NativeRemotePlayer Player => NativeRemotePlayerRegistry.Switch;

    /// <summary>Below this size a linked file is a companion artifact, not a base game.</summary>
    private const long MinimumImageBytes = 1024 * 1024;

    // The version tag is optional: Eglantine's NUP bundles (and some dumps) carry only the title id, and
    // the base-title suffix "000" already tells a base game from an update (…800) or DLC.
    [GeneratedRegex(@"\[(?<titleId>[0-9a-fA-F]{16})\](?:\[v(?<version>\d+)\])?", RegexOptions.CultureInvariant)]
    private static partial Regex TitleIdentity();

    public static NativeLaunchCandidate? SelectBaseGame(IReadOnlyList<NativeLaunchCandidate> candidates,
        SwitchFamily? family = null)
    {
        var player = (family ?? SwitchFamily.Switch).Player;
        var eligible = EligibleBaseGames(candidates)
            .Where(item => player.AcceptsExtension(item.Candidate.RelativePath)).ToArray();

        var xci = eligible.Where(item => Path.GetExtension(item.Candidate.RelativePath).Equals(".xci", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (xci.Length == 1) return xci[0].Candidate;
        if (xci.Length > 1) return null;

        var nsp = eligible.Where(item => Path.GetExtension(item.Candidate.RelativePath).Equals(".nsp", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (nsp.Length == 1) return nsp[0].Candidate;
        if (nsp.Length > 1) return null;

        // A NUP carries the base game together with its updates, so one unique bundle is enough.
        var nup = eligible.Where(item => Path.GetExtension(item.Candidate.RelativePath).Equals(".nup", StringComparison.OrdinalIgnoreCase)).ToArray();
        return nup.Length == 1 ? nup[0].Candidate : null;
    }

    public static NativeRemotePlayCapability EvaluateCapability(Guid gameId, bool isSwitchGame,
        bool runtimeReady, bool productionKeysReady, IReadOnlyList<NativeLaunchCandidate> candidates,
        DateTimeOffset? checkedAt = null, bool vaultBacked = false, SwitchFamily? family = null)
    {
        family ??= SwitchFamily.Switch;
        var player = family.Player;
        var now = checkedAt ?? DateTimeOffset.UtcNow;
        if (!isSwitchGame)
            return Unavailable(NativeRemotePlayState.UnsupportedPlatform,
                $"Only {family.Console} games can use the isolated {player.Emulator} player.");
        if (!runtimeReady)
            return Unavailable(NativeRemotePlayState.RuntimeUnavailable,
                $"The isolated {player.Emulator} runtime or exact-title controller is not available.");
        if (!productionKeysReady)
            return Unavailable(NativeRemotePlayState.MissingKeys,
                family == SwitchFamily.Switch
                    ? "Select your own prod.keys in Settings before starting this game."
                    : $"Select your own {family.Console} prod.keys in Settings before starting this game.");
        if (candidates.Count == 0)
            return Unavailable(NativeRemotePlayState.MissingGame,
                "No linked XCI or NSP was found for this game.");

        var selected = SelectBaseGame(candidates, family);
        if (selected is null)
        {
            if (!candidates.Any(candidate => candidate.SourceReadOnly))
                return Unavailable(NativeRemotePlayState.SourceNotReadOnly,
                    "The linked Switch source is not mounted read-only, so playback is blocked.");
            if (EligibleBaseGames(candidates).Length == 0)
                return Unavailable(NativeRemotePlayState.MissingBaseGame,
                    "Linked Switch files were found, but none is a qualified base game. Add the base XCI or NSP; updates and DLC cannot start alone.");
            return Unavailable(NativeRemotePlayState.AmbiguousMapping,
                "Ludarium could not identify one unique read-only base XCI or NSP for this game.");
        }

        return NativeRemotePlayPolicy.Available(player, gameId,
            $"The exact linked base game is ready in the isolated {player.Emulator} player.", now, family.Platform, vaultBacked);

        NativeRemotePlayCapability Unavailable(NativeRemotePlayState state, string message) =>
            NativeRemotePlayPolicy.Unavailable(player, gameId, state, message, now,
                isSwitchGame ? family.Platform : null);
    }

    private static (NativeLaunchCandidate Candidate, Match Match)[] EligibleBaseGames(
        IReadOnlyList<NativeLaunchCandidate> candidates) => candidates
        .Where(candidate => candidate.SourceReadOnly && candidate.Size > MinimumImageBytes)
        .Select(candidate => (Candidate: candidate, Match: TitleIdentity().Match(candidate.RelativePath)))
        .Where(item => item.Match.Success && item.Match.Groups["titleId"].Value.EndsWith("000", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    public static string ToRuntimePath(string relativePath, string catalogPrefix, SwitchFamily? family = null) =>
        NativeRemotePlayPolicy.ToRuntimePath(relativePath, catalogPrefix, (family ?? SwitchFamily.Switch).Player.Extensions);
}
