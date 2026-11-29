using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>One stored version as retention and the package list see it. <see cref="InUse"/> is only filled where it is asked for (the retention rows).</summary>
public sealed class BuiltInVersionRow
{
    public int Id { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }

    public DateTimeOffset PublishedDate { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>True when a release selects this version (see <c>ReleaseSelectionSql</c>).</summary>
    public bool InUse { get; set; }

    /// <summary>True when the version's file was removed after its deployments (an ephemeral upload): the row stays, but the version can no longer be deployed.</summary>
    public bool FileRemoved { get; set; }
}

/// <summary>
/// Which of a package's versions is its highest. Versions are compared with the feed's version order (<c>FeedVersion</c>, SemVer 2.0 precedence); one that does
/// not parse as a version ranks below every one that does, and among versions the order cannot separate the newest published wins, then the highest row id.
/// </summary>
public static class BuiltInVersionOrder
{
    public static string HighestVersion(IEnumerable<BuiltInVersionRow> rows) => Highest(rows)?.Version;

    public static BuiltInVersionRow Highest(IEnumerable<BuiltInVersionRow> rows)
    {
        BuiltInVersionRow best = null;

        foreach (var row in rows)
        {
            if (best == null || Compare(row, best) > 0) best = row;
        }

        return best;
    }

    // Positive when left is the higher version.
    private static int Compare(BuiltInVersionRow left, BuiltInVersionRow right)
    {
        var leftParsed = FeedVersion.TryParse(left.Version, out var leftVersion);
        var rightParsed = FeedVersion.TryParse(right.Version, out var rightVersion);

        if (leftParsed != rightParsed) return leftParsed ? 1 : -1;

        var byVersion = leftParsed ? leftVersion.CompareTo(rightVersion) : 0;

        if (byVersion != 0) return byVersion;

        var byDate = left.PublishedDate.CompareTo(right.PublishedDate);

        return byDate != 0 ? byDate : left.Id.CompareTo(right.Id);
    }
}
