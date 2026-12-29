using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Security.Redaction;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>A variable's value as it is, never encrypted.</summary>
internal sealed record KnownValue(string Name, string Value, bool IsSensitive);

/// <summary>
/// Takes the values of variables out of a text: as they are, in Base64, as an address or JSON writes them, the lines of a long one, and the password inside a connection string. Of a value that is no secret, a switch or a short
/// number stays, since taking every "true" and every port out would leave nothing to understand.
/// </summary>
internal sealed class FailureSecrets
{
    // Shorter ones are left to the search for whole words: anywhere else they would blank out unrelated text.
    private const int MinLengthAnywhere = 4;
    private const int MaxHarmlessDigits = 5;

    // The password of scheme://user:password@host, which itself may hold an "@" that was not written as %40.
    private static readonly Regex PasswordOfAddress = Pattern(@"://[^/?#:@\s]*:(?<secret>[^/?#\s]+)@");

    // Password=...; and its like, in a connection string or in the query of an address.
    private static readonly Regex NamedPart = Pattern(@"(?:pass(?:word|wd)?|pwd|secret|token|key|credential|sig(?:nature)?)\s*=\s*(?:""(?<secret>[^""]+)""|'(?<secret>[^']+)'|(?<secret>[^;&\s""']+))");

    private readonly SensitiveValueMasker _anywhere;
    private readonly string[] _wholeWords;

    public FailureSecrets(IEnumerable<KnownValue> values)
    {
        var secrets = values.Where(v => !string.IsNullOrWhiteSpace(v.Value) && !IsHarmless(v)).SelectMany(PartsOf).Distinct().ToList();

        _anywhere = new SensitiveValueMasker(secrets.Where(s => s.Value.Length >= MinLengthAnywhere).SelectMany(s => FormsOf(s.Value)));
        _wholeWords = secrets.Where(s => s.IsSensitive && s.Value.Length < MinLengthAnywhere).Select(s => s.Value).Distinct(StringComparer.Ordinal).ToArray();
    }

    // The log a text comes from was masked once already, with another sign.
    public string Hide(string text)
    {
        var hidden = _anywhere.Mask(text).Replace(SensitiveValueMasker.MaskToken, SecretRedactor.Marker, StringComparison.Ordinal);

        return _wholeWords.Aggregate(hidden, HideWord);
    }

    private static bool IsHarmless(KnownValue known)
    {
        if (known.IsSensitive || VariableClassifier.NamesSecret(known.Name, known.Value)) return false;

        return bool.TryParse(known.Value, out _) || (known.Value.Length <= MaxHarmlessDigits && known.Value.All(char.IsAsciiDigit));
    }

    // What stands inside a value as its password is a secret, whatever is said of the whole.
    private static IEnumerable<(string Value, bool IsSensitive)> PartsOf(KnownValue known)
    {
        yield return (known.Value, known.IsSensitive);
        yield return (known.Value.Trim(), known.IsSensitive);
        // As the text is by the time it is searched.
        yield return (OutputCleaner.Readable(known.Value), known.IsSensitive);

        foreach (var match in PasswordOfAddress.Matches(known.Value).Concat(NamedPart.Matches(known.Value)))
        {
            var part = match.Groups["secret"].Value;

            yield return (part, true);
            yield return (Uri.UnescapeDataString(part), true);
        }
    }

    private static IEnumerable<string> FormsOf(string value)
    {
        yield return value;

        foreach (var written in new[] { Uri.EscapeDataString(value), WebUtility.UrlEncode(value) })
        {
            yield return written;
            yield return LowerEscapes.Replace(written, m => m.Value.ToLowerInvariant());
        }

        yield return JavaScriptEncoder.Default.Encode(value);
        yield return JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(value);
    }

    private static readonly Regex LowerEscapes = Pattern("%[0-9a-f]{2}");

    private static string HideWord(string text, string word)
    {
        var result = new StringBuilder(text.Length);
        var at = 0;

        for (var found = text.IndexOf(word, StringComparison.Ordinal); found >= 0; found = text.IndexOf(word, found + 1, StringComparison.Ordinal))
        {
            if (found < at || IsPartOfWord(text, found - 1) || IsPartOfWord(text, found + word.Length)) continue;

            result.Append(text, at, found - at).Append(SecretRedactor.Marker);
            at = found + word.Length;
        }

        return result.Append(text, at, text.Length - at).ToString();
    }

    private static bool IsPartOfWord(string text, int at) => at >= 0 && at < text.Length && (char.IsLetterOrDigit(text[at]) || text[at] == '_');

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
}
