using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.Security.Redaction;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>Makes of what an app wrote what may be shown and sent. It is the one way for both, so they cannot differ.</summary>
internal static class OutputCleaner
{
    public const int MaxLineLength = 1000;

    // The colours of a terminal, and the titles it is given.
    private static readonly Regex TerminalCodes = new(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)?|[@-Z\\^_])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Throws when the search for secrets takes longer than <paramref name="limit"/>: then nothing of the text may be used.</summary>
    public static List<string> Clean(IEnumerable<string> lines, FailureSecrets secrets, TimeSpan limit, CancellationToken ct)
    {
        var readable = string.Join('\n', lines.Select(Readable));

        return SecretRedactor.Redact("output.txt", secrets.Hide(readable), limit, ct).Text.Split('\n').Select(l => l.TrimEnd()).ToList();
    }

    /// <summary>The end of the lines. Only for a text that is clean: cut before, half a value could be left that nobody recognises.</summary>
    public static List<string> LastOf(IReadOnlyList<string> clean, int maxLines, int maxBytes)
    {
        var kept = new List<string>();
        var bytes = 0;

        foreach (var line in clean.Where(l => l.Length > 0).Reverse().Take(maxLines).Select(Shorten))
        {
            bytes += Encoding.UTF8.GetByteCount(line) + 1;

            if (bytes > maxBytes) break;

            kept.Add(line);
        }

        kept.Reverse();

        return kept;
    }

    private static string Shorten(string line)
    {
        if (line.Length <= MaxLineLength) return line;

        var end = char.IsHighSurrogate(line[MaxLineLength - 1]) ? MaxLineLength - 1 : MaxLineLength;

        return line[..end] + "…";
    }

    // First of all: a value with a character in it that nobody sees is not found as that value, and still read as it. What begins a new line for some who read it begins one for all.
    public static string Readable(string line)
    {
        var text = new StringBuilder();

        foreach (var rune in TerminalCodes.Replace(line ?? string.Empty, string.Empty).EnumerateRunes())
        {
            if (rune.Value is '\t') text.Append('\t');
            else if (rune.Value is '\n' or '\r' or '\v' or '\f' or 0x85 or 0x2028 or 0x2029) text.Append('\n');
            else if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format)) text.Append(rune);
        }

        return text.ToString();
    }
}
