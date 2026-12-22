using System.Globalization;
using System.Text;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Text shown to a person who decides on it (a plan's details, the confirmation summary). Any value in it may come from a caller (a project name, a role, a
/// step property), so a value can never start a line of its own or reorder what is shown: every control character (line breaks, tabs), format character
/// (bidirectional overrides, zero-width characters) and line or paragraph separator is written out as <c>\uXXXX</c>, and a value is cut at a length a
/// person can read, with an ellipsis.
/// </summary>
public static class PersonText
{
    public const int MaxValueLength = 120;

    public const int MaxLineLength = 400;

    /// <summary>A prompted value or comment a person must be able to read whole (a payload hidden after a short cut would be approved unseen).</summary>
    public const int MaxLongValueLength = 2000;

    /// <summary>A detail line of a confirmation: room for a <see cref="MaxLongValueLength"/> value with its name and note, so showing it again never cuts it.</summary>
    public const int MaxDetailLength = 4000;

    public static string Value(string text) => Clean(text, MaxValueLength);

    public static string Line(string text) => Clean(text, MaxLineLength);

    public static string LongValue(string text) => Clean(text, MaxLongValueLength);

    public static string Detail(string text) => Clean(text, MaxDetailLength);

    /// <summary>Whether the text holds a character <see cref="Clean"/> would escape.</summary>
    public static bool HasHiddenCharacters(string text) => !string.IsNullOrEmpty(text) && text.Any(IsHidden);

    public static string Clean(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var escaped = new StringBuilder(text.Length);

        foreach (var character in text) escaped.Append(IsHidden(character) ? $"\\u{(int)character:X4}" : character);

        return escaped.Length <= maxLength ? escaped.ToString() : escaped.ToString(0, maxLength) + "…";
    }

    private static bool IsHidden(char character) => char.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
