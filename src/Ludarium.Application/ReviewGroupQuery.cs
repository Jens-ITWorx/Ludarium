using Ludarium.Domain;

namespace Ludarium.Application;

public enum ReviewGroupOrder { Recommended, Impact, Newest }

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
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
