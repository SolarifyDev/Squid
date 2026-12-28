using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>A variable as a file of the project names it. <see cref="Value"/> is null when there is none, or when it runs over several lines.</summary>
internal sealed record ExampleVariable(string Name, string Value, int? Line)
{
    /// <summary>The file asks for a random value to be made.</summary>
    public bool Generated { get; init; }

    /// <summary>The file says the app can do without it.</summary>
    public bool Optional { get; init; }

    /// <summary>How many lines after its own were read as part of this value although they may not be: a stray quote takes in everything up to the next one.</summary>
    public int DoubtfulLines { get; init; }
}

/// <summary>Reads the <c>NAME=value</c> lines of a dotenv file: an optional <c>export</c>, quotes, comments, and values quoted over several lines. Any other line is skipped; nothing in it is ever evaluated.</summary>
internal static class EnvExampleParser
{
    public const int MaxNameLength = 128;

    private const string KeyBlockStart = "-----BEGIN";
    private const string KeyBlockEnd = "-----END";

    private static readonly Regex Assignment = new(@"^\s*(?:export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<value>.*)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static IEnumerable<ExampleVariable> Parse(string text)
    {
        var lines = text.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var match = Assignment.Match(lines[i].TrimEnd('\r'));

            if (!match.Success || match.Groups["name"].Length > MaxNameLength) continue;

            var line = i + 1;
            var value = match.Groups["value"].Value;
            var end = EndOfValue(lines, i, value);

            yield return new ExampleVariable(match.Groups["name"].Value, end > i ? null : Unquote(value), line) { DoubtfulLines = IsClosedKeyBlock(lines, end, value) ? 0 : end - i };

            i = end;
        }
    }

    // The line the value ends on: a later one for a key block, or for a quote that closes further down. Its lines must not be read as assignments of their own: the last
    // line of a key ("QUJD==") looks like one, and part of the key would be recorded as a name. A quote that never closes is taken as a stray one.
    private static int EndOfValue(string[] lines, int start, string value)
    {
        if (value.Length == 0) return start;

        if (value[0] is '"' or '\'' or '`') return value.IndexOf(value[0], 1) > 0 ? start : NextLineWith(lines, start, value[0].ToString()) ?? start;

        return value.StartsWith(KeyBlockStart, StringComparison.Ordinal) && !value.Contains(KeyBlockEnd, StringComparison.Ordinal) ? NextLineWith(lines, start, KeyBlockEnd) ?? lines.Length - 1 : start;
    }

    private static bool IsClosedKeyBlock(string[] lines, int end, string value) => value.TrimStart('"', '\'', '`').StartsWith(KeyBlockStart, StringComparison.Ordinal) && lines[end].Contains(KeyBlockEnd, StringComparison.Ordinal);

    private static int? NextLineWith(string[] lines, int start, string text)
    {
        var found = Array.FindIndex(lines, start + 1, l => l.Contains(text, StringComparison.Ordinal));

        return found < 0 ? null : found;
    }

    private static string Unquote(string value)
    {
        if (value.Length > 0 && value[0] is '"' or '\'' or '`')
        {
            var close = value.IndexOf(value[0], 1);

            return close > 0 ? value[1..close] : value[1..].Trim();
        }

        var comment = value.StartsWith('#') ? 0 : value.IndexOf(" #", StringComparison.Ordinal);

        return (comment >= 0 ? value[..comment] : value).Trim();
    }
}
