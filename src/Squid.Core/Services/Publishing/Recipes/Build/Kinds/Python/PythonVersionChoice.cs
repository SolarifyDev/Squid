using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;

/// <summary>Which of the Python versions Squid builds with fits what a project asks for: a version, or a range as Python's tools and Poetry write them.</summary>
public static class PythonVersionChoice
{
    /// <summary>Not the newest: packages with parts in C often have none ready for that one.</summary>
    public const PythonRelease Default = PythonRelease.Python312;

    private const int Python = 3;
    private const int NoLimit = int.MaxValue;

    // The default first, then the nearest to it.
    private static readonly int[] Offered = Enum.GetValues<PythonRelease>().Select(r => (int)r).OrderBy(minor => Math.Abs(minor - (int)Default)).ThenBy(minor => minor).ToArray();

    private static readonly Regex Limit = StackRules.Pattern(@"^\s*(?<sign>===|==|~=|!=|>=|<=|>|<|\^|~)?\s*(?<major>[0-9]{1,3})(?:\.(?<minor>[0-9]{1,3}))?(?<patch>\.[0-9]{1,3})?(?:\.?[A-Za-z0-9.*+-]*)?\s*$");

    /// <summary>The version to build with, and whether the project allows it. Where it allows the one the app was built with before, that one stays.</summary>
    public static (PythonRelease Release, bool Fits) For(string asked, string before = null)
    {
        var ranges = (string.IsNullOrWhiteSpace(asked) ? "*" : asked).Split("||").Select(RangeOf).Where(r => r != null).Select(r => r.Value).ToList();

        foreach (var minor in Offered.OrderByDescending(minor => Written((PythonRelease)minor) == before))
            if (ranges.Exists(r => r.From <= minor && minor <= r.To)) return ((PythonRelease)minor, true);

        return (Nearest(ranges), false);
    }

    public static string Written(PythonRelease release) => string.Create(CultureInfo.InvariantCulture, $"{Python}.{(int)release}");

    // An older one gets the oldest offered, a newer one the newest, and a text nobody understands the default.
    private static PythonRelease Nearest(List<(int From, int To)> ranges)
    {
        if (ranges.Count == 0) return Default;

        return ranges.TrueForAll(r => r.To < Offered.Min()) ? (PythonRelease)Offered.Min() : ranges.TrueForAll(r => r.From > Offered.Max()) ? (PythonRelease)Offered.Max() : Default;
    }

    // The minor versions of Python 3 a range has room for; null when it has none, or says nothing.
    private static (int From, int To)? RangeOf(string text)
    {
        if (text.Trim() == "*") return (0, NoLimit);

        var limits = text.Split(',').Select(part => Limit.Match(part)).ToList();

        if (limits.Exists(l => !l.Success)) return null;

        var rooms = limits.Where(l => l.Groups["sign"].Value != "!=").Select(RoomOf).ToList();

        if (rooms.Count == 0) return (0, NoLimit);

        var (from, to) = (rooms.Max(r => r.From), rooms.Min(r => r.To));

        return from <= to ? (from, to) : null;
    }

    private static (int From, int To) RoomOf(Match limit)
    {
        var minor = MinorOf(limit);
        var hasMinor = limit.Groups["minor"].Success;

        return limit.Groups["sign"].Value switch
        {
            ">=" or ">" => (minor, NoLimit),
            // Squid's versions are the newest of their line, so "<3.13", "<3.13.2" and "<=3.13" leave no room for 3.13.
            "<" or "<=" => (0, minor == NoLimit ? NoLimit : minor - 1),
            "^" => (minor, NoLimit),
            "~=" when !limit.Groups["patch"].Success => (minor, NoLimit),
            _ => hasMinor ? (minor, minor) : (minor, NoLimit)
        };
    }

    // "<4" is above every version of Python 3, and Python 2 below.
    private static int MinorOf(Match limit)
    {
        var major = int.Parse(limit.Groups["major"].Value, CultureInfo.InvariantCulture);

        if (major != Python) return major > Python ? NoLimit : 0;

        return limit.Groups["minor"].Success ? int.Parse(limit.Groups["minor"].Value, CultureInfo.InvariantCulture) : 0;
    }
}
