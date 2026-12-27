using System.Buffers;
using System.Text;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle;

/// <summary>
/// Replaces sensitive values in a log. Logs are masked line by line, so of a value with several lines (a private key, a service account's JSON) each line counts as
/// well, and of every value the Base64 form in which it is handed to a script.
/// </summary>
public sealed class SensitiveValueMasker
{
    public const string MaskToken = "********";

    /// <summary>A shorter line of a value ("}", "data:") says nothing, and masking it would blank out unrelated text.</summary>
    public const int MinLineLength = 6;

    private const int MinValueLength = 4;
    private const string KeyBlockMarker = "-----";

    private readonly string[] _wholeValues;
    private readonly string[] _sortedValues;
    private readonly SearchValues<string> _anyValue;

    public SensitiveValueMasker(IEnumerable<string> sensitiveValues)
    {
        var values = sensitiveValues.Where(v => !string.IsNullOrWhiteSpace(v) && v.Length >= MinValueLength).Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length).ToArray();

        _wholeValues = values;
        _sortedValues = values.SelectMany(FormsOf).Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length).ToArray();
        _anyValue = SearchValues.Create(_sortedValues, StringComparison.Ordinal);
    }

    public int ValueCount => _wholeValues.Length;

    public string Mask(string text)
    {
        // Nearly every line holds none, and finding that out takes one pass however many values there are.
        if (string.IsNullOrEmpty(text) || _sortedValues.Length == 0 || !text.AsSpan().ContainsAny(_anyValue)) return text;

        return Replace(text, _sortedValues);
    }

    /// <summary>
    /// Masks a value only where it stands whole and as it is. For a service message that is read and not shown: a script hands a value to the next step in Base64, and
    /// one line of a secret may be an ordinary word, so <see cref="Mask"/> would change what the next step gets.
    /// </summary>
    public string MaskWholeValues(string text) => string.IsNullOrEmpty(text) ? text : Replace(text, _wholeValues);

    private static string Replace(string text, string[] values)
    {
        foreach (var value in values)
            text = text.Replace(value, MaskToken, StringComparison.Ordinal);

        return text;
    }

    private static IEnumerable<string> FormsOf(string value)
    {
        yield return value;
        yield return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        if (value.AsSpan().IndexOfAny('\n', '\r') < 0) yield break;

        // The first and last line of a key say only that it is one.
        foreach (var line in value.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.Length >= MinLineLength && !l.StartsWith(KeyBlockMarker, StringComparison.Ordinal)))
            yield return line;
    }
}
