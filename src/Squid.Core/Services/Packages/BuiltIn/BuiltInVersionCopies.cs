using System.Globalization;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>What a copy of a stored version is called. It sorts right above the version it was made of, and below whatever comes after that: the final version of a pre-release, the next patch.</summary>
public static class BuiltInVersionCopies
{
    private const int Numbers = 4;

    /// <summary>The first name that is not taken.</summary>
    /// <param name="isCopy">The version is a copy itself. The new one is counted on from it, instead of being named after it.</param>
    public static string NextFree(string version, bool isCopy, IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (name, last) = Split(version, isCopy);

        while (true)
        {
            var next = $"{name}.{(++last).ToString(CultureInfo.InvariantCulture)}";

            if (!used.Contains(next)) return next;
        }
    }

    // A fourth number would put a pre-release above its final version, so it gets one more identifier. So does a name that is no version: among those the newest is the highest.
    private static (string Name, long Last) Split(string version, bool isCopy)
    {
        if (!FeedVersion.TryParse(version, out var parsed) || parsed.IsPreRelease) return isCopy ? Cut(version) : (version, 0);

        var missing = Numbers - version.Split('.').Length;

        return missing == 0 ? Cut(version) : (version + string.Concat(Enumerable.Repeat(".0", missing - 1)), 0);
    }

    private static (string Name, long Last) Cut(string version)
    {
        var dot = version.LastIndexOf('.');

        return dot > 0 && long.TryParse(version.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last < long.MaxValue ? (version[..dot], last) : (version, 0);
    }
}
