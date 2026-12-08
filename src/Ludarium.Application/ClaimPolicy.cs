using Ludarium.Domain;

namespace Ludarium.Application;

public static class ClaimPolicy
{
    public static MetadataClaim? SelectEffective(IEnumerable<MetadataClaim> claims)
    {
        var materialized = claims.ToArray();
        var superseded = materialized.Where(x => x.SupersedesId is not null).Select(x => x.SupersedesId!.Value).ToHashSet();
        return materialized.Where(x => !superseded.Contains(x.Id))
            .OrderByDescending(x => x.ManualLock)
            .ThenByDescending(x => x.Confidence)
            .ThenByDescending(x => x.CreatedAt)
            .FirstOrDefault();
    }
}
