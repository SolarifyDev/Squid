using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Inspectors.Stack;

/// <summary>One package a manifest asks for, and the line (from 1) that says so.</summary>
internal sealed record ManifestDependency(string Name, int Line);

/// <summary>Reads the names of the packages a manifest asks for. It knows formats, not frameworks: what a name means is a line of <see cref="StackRules"/>.</summary>
internal static class ManifestReader
{
    /// <summary>The property names of the given top-level objects of a JSON manifest. A file that is not valid JSON names nothing.</summary>
    public static Func<string, IEnumerable<ManifestDependency>> JsonObjects(params string[] sections) => text => ReadJson(text, sections);

    /// <summary>Every match, line by line, of a pattern whose <c>name</c> group is the package. A line that matches <paramref name="except"/> names none.</summary>
    public static Func<string, IEnumerable<ManifestDependency>> Lines(string pattern, string except = null)
    {
        var regex = StackRules.Pattern(pattern);
        var skipped = except == null ? null : StackRules.Pattern(except);

        return text => Matches(regex, text, skipped).Select(m => new ManifestDependency(m.Match.Groups["name"].Value, m.Line));
    }

    /// <summary>The matches of a pattern in each line of a text, with the line's number from 1. A line that matches <paramref name="except"/> is left out.</summary>
    public static IEnumerable<(Match Match, int Line)> Matches(Regex regex, string text, Regex except = null) => text.Split('\n').SelectMany((line, index) => except?.IsMatch(line) == true ? [] : regex.Matches(line).Select(m => (m, index + 1)));

    private static List<ManifestDependency> ReadJson(string text, string[] sections)
    {
        var found = new List<ManifestDependency>();

        try
        {
            Collect(Encoding.UTF8.GetBytes(text), sections, found);
        }
        // An invalid UTF-16 surrogate in a string makes reading it throw InvalidOperationException rather than JsonException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }

        return found;
    }

    private static void Collect(byte[] json, string[] sections, List<ManifestDependency> found)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var section = string.Empty;
        var line = 1;
        var counted = 0;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth > 2) continue;

            if (reader.CurrentDepth == 1) section = reader.GetString();
            else if (sections.Contains(section, StringComparer.Ordinal))
            {
                var at = (int)reader.TokenStartIndex;

                line += json.AsSpan(counted, at - counted).Count((byte)'\n');
                counted = at;

                found.Add(new ManifestDependency(reader.GetString(), line));
            }
        }
    }
}
