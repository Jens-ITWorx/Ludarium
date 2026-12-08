using Ludarium.Domain;

namespace Ludarium.Application;

public enum ReviewGroupOrder { Recommended, Impact, Newest }

/// <summary>
/// How review rows are gathered into groups: by the title folder the scan groups games by
/// (<c>PC/&lt;title&gt;/*</c>, <c>roms/&lt;platform&gt;/&lt;title&gt;/*</c>, <c>&lt;release&gt;/*</c>), or by the
/// file's own folder.
/// </summary>
public enum ReviewGrouping { Title, Folder }

public sealed record ReviewGroupQuery
{
    public ReviewState State { get; init; } = ReviewState.Open;
    public string? Category { get; init; }
    public string? Search { get; init; }
    public string? Library { get; init; }
    public string? Platform { get; init; }
    public Severity? Severity { get; init; }
    public DateTimeOffset? Since { get; init; }
    public ReviewGroupOrder Order { get; init; } = ReviewGroupOrder.Recommended;
    public ReviewGrouping Grouping { get; init; } = ReviewGrouping.Title;

    /// <summary>Whether reviews of files in disabled libraries are included; by default they are not.</summary>
    public bool IncludeDisabledLibraries { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
