namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>
/// The one definition of which versions a retention run deletes, used by the real run and by the preview alike. A version goes only when it was published before the
/// cutoff, no release selects it, and it is neither the highest version of its package nor the highest one that still holds its file: every package always keeps its
/// newest version, and the newest one a new release can still deploy.
/// </summary>
public static class BuiltInRetentionSelector
{
    public static List<BuiltInVersionRow> SelectExpired(IEnumerable<BuiltInVersionRow> rows, DateTimeOffset cutoff)
    {
        return rows.GroupBy(r => r.PackageId, StringComparer.OrdinalIgnoreCase).SelectMany(package => ExpiredOf(package.ToList(), cutoff)).ToList();
    }

    private static IEnumerable<BuiltInVersionRow> ExpiredOf(List<BuiltInVersionRow> versions, DateTimeOffset cutoff)
    {
        var highest = BuiltInVersionOrder.Highest(versions);
        var highestStored = HighestStored(versions);

        return versions.Where(v => !ReferenceEquals(v, highest) && !ReferenceEquals(v, highestStored) && !v.InUse && v.PublishedDate < cutoff);
    }

    // An ephemeral version whose file was removed can be the highest, yet the version list leaves it out of a new release: the highest stored one stands in for it.
    private static BuiltInVersionRow HighestStored(List<BuiltInVersionRow> versions) => BuiltInVersionOrder.Highest(versions.Where(v => !v.FileRemoved));
}
