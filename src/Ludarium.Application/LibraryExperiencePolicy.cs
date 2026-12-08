using System.Text.RegularExpressions;
using Ludarium.Domain;

namespace Ludarium.Application;

public static partial class LibraryExperiencePolicy
{
    /// <summary>
    /// The regular-expression alternation a derived title strips from its end, longest first.
    /// </summary>
    /// <remarks>
    /// One vocabulary, derived from what the identifier recognises, so a format added there cannot
    /// leave its extension sitting in a title. The extras are container formats Ludarium accepts by
    /// name without classifying them by extension.
    /// </remarks>
    public static string TitleExtensionPattern { get; } = string.Join('|', ArtifactAnalysis.KnownExtensions
        .Concat(["wad", "wua"])
        .Select(Regex.Escape)
        .OrderByDescending(extension => extension.Length)
        .ThenBy(extension => extension, StringComparer.Ordinal));

    public static string CleanTitle(string value, string label = "Title") => Required(value, 200, label);

    public static GameCollectionInput Normalize(GameCollectionInput input)
    {
        var name = Required(input.Name, 120, "Collection name");
        var description = Optional(input.Description, 1000);
        var rule = input.Kind == CollectionKind.Static ? null : Normalize(input.Rule ?? new CollectionRule());
        return input with { Name = name, Description = description, Rule = rule };
    }

    public static CollectionRule Normalize(CollectionRule rule)
    {
        var tags = (rule.Tags ?? [])
            .Select(NormalizeTag)
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToArray();
        return rule with
        {
            Query = Optional(rule.Query, 200),
            Platform = Optional(rule.Platform, 80)?.ToLowerInvariant(),
            Tags = tags,
            MetadataField = Optional(rule.MetadataField, 80),
            MetadataValue = Optional(rule.MetadataValue, 200)
        };
    }

    public static string NormalizeTag(string value)
    {
        var tag = Required(value, 60, "Tag");
        tag = Whitespace().Replace(tag, " ");
        if (tag.Any(char.IsControl)) throw new ArgumentException("A tag cannot contain control characters.");
        return tag.ToLowerInvariant();
    }

    public static GameUserStateInput Normalize(GameUserStateInput input)
    {
        if (input.Rating is < 1 or > 10) throw new ArgumentException("Rating must be between 1 and 10.");
        if (input.Difficulty is < 1 or > 10) throw new ArgumentException("Difficulty must be between 1 and 10.");
        if (input.CompletionPercent is < 0 or > 100) throw new ArgumentException("Completion must be between 0 and 100 percent.");
        if (input.PlayCount < 0) throw new ArgumentException("Play count cannot be negative.");
        return input with { Notes = Optional(input.Notes, 4000), PlayCount = Math.Min(input.PlayCount, 1_000_000) };
    }

    public static GameRelationInput Normalize(GameRelationInput input)
    {
        if (input.RelatedGameId is not null && input.ArtifactId is not null)
            throw new ArgumentException("A relationship can target either a game or an artifact, not both.");
        return input with { Title = Required(input.Title, 200, "Relationship title") };
    }

    public static GameMediaInput Normalize(GameMediaInput input)
    {
        var location = Optional(input.Location, 2000);
        if (location is not null && (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("External media locations must use HTTPS.");
        return input with
        {
            Title = Required(input.Title, 200, "Media title"),
            Location = location,
            Provider = Optional(input.Provider, 80),
            ExternalId = Optional(input.ExternalId, 200)
        };
    }

    public static PlatformDefinitionInput Normalize(PlatformDefinitionInput input)
    {
        var id = Required(input.Id, 80, "Platform id").ToLowerInvariant();
        if (!PlatformId().IsMatch(id)) throw new ArgumentException("Platform id may contain lowercase letters, digits and hyphens only.");
        var aliases = input.Aliases.Select(value => Required(value, 80, "Platform alias").ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).Take(50).ToArray();
        return input with
        {
            Id = id,
            Name = Required(input.Name, 120, "Platform name"),
            Category = Required(input.Category, 80, "Platform category"),
            Aliases = aliases
        };
    }

    private static string Required(string? value, int maximum, string label) =>
        Optional(value, maximum) ?? throw new ArgumentException($"{label} is required.");

    private static string? Optional(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = value.Trim();
        if (result.Length > maximum) throw new ArgumentException($"Value cannot exceed {maximum} characters.");
        return result;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex PlatformId();
}
