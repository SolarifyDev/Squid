using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;

/// <summary>Which of the Node versions Squid builds with fits what a project asks for: a version, a range as npm writes them, or a name such as <c>lts/jod</c>.</summary>
public static class NodeVersionChoice
{
    private const int NoLimit = int.MaxValue;

    // Newest first: of several that fit, the newest is used.
    private static readonly int[] Offered = Enum.GetValues<NodeRelease>().Select(r => (int)r).OrderDescending().ToArray();

    private static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase) { ["lts/hydrogen"] = 18, ["lts/iron"] = 20, ["lts/jod"] = 22, ["lts/krypton"] = 24 };

    private static readonly Regex Part = StackRules.Pattern(@"(?<sign>>=|<=|>|<|\^|~|=)?\s*v?(?<major>[0-9]{1,3})(?<rest>(?:\.[0-9xX*]+){0,2})(?:-[0-9A-Za-z.-]+)?");
    private static readonly Regex Hyphen = StackRules.Pattern(@"^\s*v?(?<from>[0-9]{1,3})[0-9.xX*]*\s+-\s+v?(?<to>[0-9]{1,3})[0-9.xX*]*\s*$");

    /// <summary>The version to build with, and whether the project allows it. Where it allows the one the app was built with before, that one stays.</summary>
    public static (NodeRelease Release, bool Fits) For(string asked, string before = null)
    {
        var offered = Offered.OrderByDescending(major => Written(major) == before).ToArray();

        if (string.IsNullOrWhiteSpace(asked) || asked.Trim() is "*" or "x") return ((NodeRelease)offered[0], true);
        if (asked.Trim() is "lts/*" or "latest" or "node") return ((NodeRelease)Offered[0], true);

        var ranges = RangesOf(asked);

        foreach (var major in offered)
            if (ranges.Any(r => r.From <= major && major <= r.To)) return ((NodeRelease)major, true);

        // An older one gets the oldest offered, the smallest step; a newer one, or a text nobody understands, the newest.
        return ((NodeRelease)(ranges.Count > 0 && ranges.All(r => r.To < Offered[^1]) ? Offered[^1] : Offered[0]), false);
    }

    private static List<(int From, int To)> RangesOf(string asked)
    {
        if (Names.TryGetValue(asked.Trim(), out var named)) return [(named, named)];

        return asked.Split("||").Select(RangeOf).Where(r => r != null).Select(r => r.Value).ToList();
    }

    // The major versions a range has room for; null when it has none, or says nothing.
    private static (int From, int To)? RangeOf(string text)
    {
        if (text.Trim() is "*" or "x") return (0, NoLimit);

        if (Hyphen.Match(text) is { Success: true } span) return (Number(span.Groups["from"]), Number(span.Groups["to"]));

        var limits = Part.Matches(text).Select(LimitOf).ToList();

        if (limits.Count == 0) return null;

        var (from, to) = (limits.Max(l => l.From), limits.Min(l => l.To));

        return from <= to ? (from, to) : null;
    }

    private static (int From, int To) LimitOf(Match part)
    {
        var major = Number(part.Groups["major"]);
        var rest = part.Groups["rest"].Value;

        return part.Groups["sign"].Value switch
        {
            ">=" => (major, NoLimit),
            ">" => (rest.Length > 0 ? major : major + 1, NoLimit),
            "<=" => (0, major),
            // "<22.3" still has room for 22.0; "<22" and "<22.0.0" do not.
            "<" => (0, rest.Any(c => c is >= '1' and <= '9') ? major : major - 1),
            _ => (major, major)
        };
    }

    private static string Written(int major) => major.ToString(CultureInfo.InvariantCulture);

    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
}
