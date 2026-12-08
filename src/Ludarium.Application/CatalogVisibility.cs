using System.Text.RegularExpressions;

namespace Ludarium.Application;

/// <summary>
/// The single catalog visibility specification used by in-memory policy checks and
/// PostgreSQL-backed catalog queries. Support content remains persisted as evidence,
/// but is not presented as a game.
/// </summary>
public static partial class CatalogVisibility
{
    public static bool IsVisibleTitle(string title) =>
        !string.IsNullOrWhiteSpace(title) && !ExcludedTitle().IsMatch(title.Trim());

    public static string SqlPredicate(string alias = "g") =>
        $"NOT ({alias}.title ~* '^(steam|fmt-v[0-9].*|frosty[[:space:]]+mod[[:space:]]+tool.*|.*dlc[[:space:]]+unlocker.*)$')";

    [GeneratedRegex(@"(?i)^(?:steam|fmt-v\d.*|frosty\s+mod\s+tool.*|.*dlc\s+unlocker.*)$")]
    private static partial Regex ExcludedTitle();
}
