using System.Globalization;
using System.Text;

namespace Squid.Core.Services.Identity;

/// <summary>
/// Turns a request's <c>User-Agent</c> into what an audit event may store. The header is caller-controlled text that is later shown in the UI,
/// so control and format characters (line breaks, escapes, bidi overrides) and malformed surrogates are dropped, and the result is cut to
/// the column length without splitting a character. Blank input, or input with nothing printable, becomes null.
/// </summary>
public static class UserAgentSanitizer
{
    /// <summary>The length of <c>event.user_agent</c> (<c>character varying(512)</c>); an integration test pins it to the schema.</summary>
    public const int MaxLength = 512;

    public static string Sanitize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var printable = KeepPrintable(raw.Trim()).TrimEnd();

        return printable.Length == 0 ? null : printable;
    }

    private static string KeepPrintable(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, MaxLength));

        foreach (var rune in value.EnumerateRunes())
        {
            if (!IsPrintable(rune)) continue;
            if (builder.Length + rune.Utf16SequenceLength > MaxLength) break;

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static bool IsPrintable(Rune rune) => rune != Rune.ReplacementChar && !Rune.IsControl(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format;
}
