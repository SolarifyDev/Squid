namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// The candidate closest to a misspelt name by edit distance, ignoring case: what a "did you mean" names. Null when even the closest needs more
/// edits than <see cref="MaxEditShare"/> of the name's length: a suggestion that far off misleads more than it helps.
/// </summary>
internal static class NearestName
{
    internal const double MaxEditShare = 0.4;

    internal static string Of(string name, IEnumerable<string> candidates)
    {
        name ??= string.Empty;

        var nearest = candidates.Select(c => (Candidate: c, Distance: Distance(name, c))).OrderBy(c => c.Distance).ThenBy(c => c.Candidate, StringComparer.Ordinal).FirstOrDefault();

        return nearest.Candidate != null && nearest.Distance <= name.Length * MaxEditShare ? nearest.Candidate : null;
    }

    internal static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();

        for (var i = 1; i <= a.Length; i++)
            previous = NextRow(a[i - 1], b, previous, i);

        return previous[b.Length];
    }

    private static int[] NextRow(char ca, string b, int[] previous, int i)
    {
        var current = new int[b.Length + 1];

        current[0] = i;

        for (var j = 1; j <= b.Length; j++)
        {
            var substitution = previous[j - 1] + (char.ToUpperInvariant(ca) == char.ToUpperInvariant(b[j - 1]) ? 0 : 1);

            current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), substitution);
        }

        return current;
    }
}
