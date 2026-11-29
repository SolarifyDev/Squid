namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>
/// The one definition of which versions a retention run deletes, used by the real run and by the preview alike. A version goes only when it was published before the
/// cutoff, no release selects it, and it is not the highest version of its package: every package always keeps its newest version.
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

        return versions.Where(v => !ReferenceEquals(v, highest) && !v.InUse && v.PublishedDate < cutoff);
    }
}
