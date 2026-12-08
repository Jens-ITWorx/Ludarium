using Ludarium.Domain;

namespace Ludarium.Application;

/// <summary>Games whose titles fold to the same match key: candidates for one merge.</summary>
/// <param name="SuggestedSurvivorId">The game the scan already resolves this title to, so the merge is stable.</param>
public sealed record DuplicateGameGroup(string TitleKey, string Title, Guid SuggestedSurvivorId, IReadOnlyList<DuplicateGameCandidate> Games);

/// <summary>One game in a duplicate group, with what a merge would carry over.</summary>
public sealed record DuplicateGameCandidate(Guid Id, string Title, GameOrigin Origin, long Version, int Artifacts,
    IReadOnlyList<string> Platforms, int ManualClaims, bool OnWishlist, bool HasUserState, int OperatorArtwork);

/// <summary>What merging <paramref name="MergedIds"/> into <paramref name="SurvivorId"/> would do.</summary>
/// <param name="Conflicts">Operator decisions that would contradict each other; any conflict blocks the merge.</param>
/// <param name="Notes">What the merge settles on its own, such as which user state is kept.</param>
public sealed record GameMergePreview(Guid SurvivorId, IReadOnlyList<Guid> MergedIds, string Title, int Artifacts, int Releases,
    int Claims, int Artwork, int SaveData, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Notes)
{
    public bool Allowed => Conflicts.Count == 0;
}

/// <summary>A merge as the history and undo know it.</summary>
public sealed record GameMergeSummary(Guid Id, Guid SurvivorId, IReadOnlyList<Guid> MergedIds, string Title, string Actor,
    DateTimeOffset CreatedAt, DateTimeOffset? UndoneAt);

/// <summary>A merge a newer change has overtaken; undoing it would discard that change.</summary>
public sealed class GameMergeUndoConflictException(string message) : Exception(message);

public interface IGameMergeStore
{
    Task<IReadOnlyList<DuplicateGameGroup>> ListDuplicateGamesAsync(CancellationToken cancellationToken);

    Task<GameMergePreview> PreviewGameMergeAsync(Guid survivorId, IReadOnlyList<Guid> mergedIds, CancellationToken cancellationToken);

    /// <summary>
    /// Merge games into one survivor in a single transaction (ADR 0084). Every row that referenced a merged
    /// game is moved to the survivor; the merged game rows are removed. The exact before and after state of
    /// every touched row is stored so the merge can be undone while nothing has changed since.
    /// </summary>
    /// <param name="expectedVersions">The version of each game, survivor included, the operator previewed.</param>
    /// <exception cref="ConcurrencyException">A game changed after the preview.</exception>
    /// <exception cref="ResourceConflictException">The preview reports a conflict.</exception>
    Task<GameMergeSummary> MergeGamesAsync(Guid survivorId, IReadOnlyList<Guid> mergedIds,
        IReadOnlyDictionary<Guid, long> expectedVersions, string actor, CancellationToken cancellationToken);

    /// <exception cref="GameMergeUndoConflictException">A row the merge touched has changed since.</exception>
    Task UndoGameMergeAsync(Guid mergeId, string actor, CancellationToken cancellationToken);

    Task<IReadOnlyList<GameMergeSummary>> ListGameMergesAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Remove artifact links whose game no longer exists, with an audit event; returns the count.</summary>
    Task<int> RemoveDanglingGameLinksAsync(string actor, CancellationToken cancellationToken);
}
