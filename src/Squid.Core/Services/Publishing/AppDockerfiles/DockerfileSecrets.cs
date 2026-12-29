using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>
/// Whether a line of a Dockerfile holds a secret. The text is shown to people, kept with every version and written into the image, so one does not belong there. A refusal stops a person, so what
/// Dockerfiles are full of is none: a checksum, the fingerprint of a public key, the path of a file, an address without a password, a placeholder.
/// </summary>
internal static class DockerfileSecrets
{
    // A few parts at most, so that a long text full of beginnings is not gone over once for each.
    private static readonly Regex Token = Pattern(@"(?<![A-Za-z0-9])(?:sk|rk|whsec|gh[pousr]|github_pat|glpat|npg|sbp|sb_secret|hf|npm|xox[abposr])[-_](?:[A-Za-z0-9]{1,19}-){0,6}[A-Za-z0-9]{20,}");

    private static readonly Regex AddressWithPassword = Pattern(@"://[^/\s:@""']*:(?!\$)[^/\s@""']+@");

    private static readonly Regex SignInHeader = Pattern(@"\b(?:Bearer|Basic)\s+(?<value>[A-Za-z0-9+/_\-.=]{12,})", RegexOptions.IgnoreCase);

    // NAME=value, --name=value, export NAME="value", -e NAME='value', and in a list: "NAME=value".
    private static readonly Regex Assignment = Pattern(@"(?<![\w$.\-{])-{0,2}(?<name>[A-Za-z_][\w.\-]*)=(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s""';&|,)\]]*))");

    private static readonly Regex FlagBefore = Pattern(@"(?<![\w\-])--?(?:password|passwd|pass|token|secret|api-?key|auth-?token|access-?token|client-?secret)[ \t]+(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s""'\-][^\s""']*))", RegexOptions.IgnoreCase);

    // ENV NAME value, the old way to write it.
    private static readonly Regex OldEnv = Pattern(@"^(?<name>[^\s=""']+)[ \t]+(?<value>.*)\z");

    // ${NAME:-value} gives the value when there is none.
    private static readonly Regex DefaultOfReference = Pattern(@"\$\{\w+:?-(?<value>[^}]*)\}");
    private static readonly Regex Reference = Pattern(@"\$\{[^}]*\}|\$\(.*|`.*|\$\w+");

    private static readonly Regex NamesAnAddress = Pattern(@"(?:^|_)(?:URL|URI|DSN|CONNECTION_?STRINGS?(?:_.*)?)\z");
    private static readonly Regex NamesAChecksum = Pattern(@"(?:^|_)(?:GPG|GPGKEYS?|SHA\d*|SHASUM|CHECKSUM|DIGEST|HASH|INTEGRITY)(?:_|\z)");
    private static readonly Regex Checksum = Pattern(@"^(?:sha\d{3}[:\-])?(?:(?:0x)?[0-9A-Fa-f\s]+|[A-Za-z0-9+/]{40,}={0,2})\z");
    private static readonly Regex PathOfAFile = Pattern(@"^(?:~|\.{1,2})?(?:/[A-Za-z0-9._\-]{1,40})+/?\z");

    public static bool IsIn(DockerfileInstruction instruction)
    {
        // Quotes in the middle of a value do not hide it.
        var arguments = string.Join(' ', instruction.Flags.Append(instruction.Arguments));
        var plain = arguments.Replace("\\\"", "\"", StringComparison.Ordinal);

        if (IsIn(arguments) || IsIn(arguments.Replace("\"", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal).Replace("\\", "", StringComparison.Ordinal))) return true;

        if (instruction.Name == "ENV" && OldEnv.Match(plain) is { Success: true } old && IsSecret(old.Groups["name"].Value, old.Groups["value"].Value.Trim('"', '\''))) return true;

        return Assignment.Matches(plain).Any(m => IsSecret(m.Groups["name"].Value, m.Groups["value"].Value)) || FlagBefore.Matches(plain).Any(m => IsRealValue(m.Groups["value"].Value));
    }

    /// <summary>Whether the text holds something that is a secret wherever it stands.</summary>
    public static bool IsIn(string text)
    {
        if (PlainSecretPatterns.KindOf(text) != null || Token.IsMatch(text) || AddressWithPassword.IsMatch(text)) return true;

        return SignInHeader.Matches(text).Any(m => IsRealValue(m.Groups["value"].Value));
    }

    private static bool IsSecret(string name, string value)
    {
        if (!VariableClassifier.NamesSecret(name, value)) return false;

        var words = string.Join('_', VariableName.WordsOf(name));

        // Of an address only the password in it is one, which stands behind a name of its own or before an @.
        if (NamesAnAddress.IsMatch(words)) return Assignment.Matches(value).Any(m => IsSecret(m.Groups["name"].Value, m.Groups["value"].Value));

        if (NamesAChecksum.IsMatch(words) && Checksum.IsMatch(value)) return false;

        return IsRealValue(value);
    }

    // A reference is not the value, but the text around it, or its default, may be.
    private static bool IsRealValue(string value)
    {
        var written = Reference.Replace(DefaultOfReference.Replace(value, "${value}"), "").Trim();

        return written.Length > 0 && !PathOfAFile.IsMatch(written) && !VariableRules.Placeholder.IsMatch(written);
    }

    private static Regex Pattern(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
