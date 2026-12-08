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
public static partial class SwitchLaunchPolicy
{
    public static NativeRemotePlayer Player => NativeRemotePlayerRegistry.Switch;

    /// <summary>Below this size a linked file is a companion artifact, not a base game.</summary>
    private const long MinimumImageBytes = 1024 * 1024;

    [GeneratedRegex(@"\[(?<titleId>[0-9a-fA-F]{16})\]\[v(?<version>\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex TitleIdentity();

    public static NativeLaunchCandidate? SelectBaseGame(IReadOnlyList<NativeLaunchCandidate> candidates)
    {
        var eligible = EligibleBaseGames(candidates);

        var xci = eligible.Where(item => Path.GetExtension(item.Candidate.RelativePath).Equals(".xci", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (xci.Length == 1) return xci[0].Candidate;
        if (xci.Length > 1) return null;

        var nsp = eligible.Where(item => Path.GetExtension(item.Candidate.RelativePath).Equals(".nsp", StringComparison.OrdinalIgnoreCase)).ToArray();
        return nsp.Length == 1 ? nsp[0].Candidate : null;
    }

    public static NativeRemotePlayCapability EvaluateCapability(Guid gameId, bool isSwitchGame,
        bool runtimeReady, bool productionKeysReady, IReadOnlyList<NativeLaunchCandidate> candidates,
        DateTimeOffset? checkedAt = null, bool vaultBacked = false)
    {
        var now = checkedAt ?? DateTimeOffset.UtcNow;
        if (!isSwitchGame)
            return Unavailable(NativeRemotePlayState.UnsupportedPlatform,
                "Only Nintendo Switch games can use the isolated Eden player.");
        if (!runtimeReady)
            return Unavailable(NativeRemotePlayState.RuntimeUnavailable,
                "The isolated Eden runtime or exact-title controller is not available.");
        if (!productionKeysReady)
            return Unavailable(NativeRemotePlayState.MissingKeys,
                "Select your own prod.keys in Settings before starting this game.");
        if (candidates.Count == 0)
            return Unavailable(NativeRemotePlayState.MissingGame,
                "No linked XCI or NSP was found for this game.");

        var selected = SelectBaseGame(candidates);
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

        return NativeRemotePlayPolicy.Available(Player, gameId,
            "The exact linked base game is ready in the isolated Eden player.", now, "switch", vaultBacked);

        NativeRemotePlayCapability Unavailable(NativeRemotePlayState state, string message) =>
            NativeRemotePlayPolicy.Unavailable(Player, gameId, state, message, now,
                isSwitchGame ? "switch" : null);
    }

    private static (NativeLaunchCandidate Candidate, Match Match)[] EligibleBaseGames(
        IReadOnlyList<NativeLaunchCandidate> candidates) => candidates
        .Where(candidate => candidate.SourceReadOnly && candidate.Size > MinimumImageBytes)
        .Select(candidate => (Candidate: candidate, Match: TitleIdentity().Match(candidate.RelativePath)))
        .Where(item => item.Match.Success && item.Match.Groups["titleId"].Value.EndsWith("000", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    public static string ToRuntimePath(string relativePath, string catalogPrefix) =>
        NativeRemotePlayPolicy.ToRuntimePath(relativePath, catalogPrefix, Player.Extensions);
}
