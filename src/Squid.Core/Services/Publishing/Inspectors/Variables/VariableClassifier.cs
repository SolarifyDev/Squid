using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>Says of one variable of an example file who can give it a value, and keeps the example's value only when it is a default worth using.</summary>
internal static class VariableClassifier
{
    // Enough of a value to tell what it is, as a longer one is never kept. Searching a value of a million characters would take the patterns longer than they are given.
    private const int MaxMatchedLength = PackageInspectionContext.MaxValueLength + 1;

    public static PackageVariable Classify(ExampleVariable entry, string file)
    {
        var value = entry.Value?[..Math.Min(entry.Value.Length, MaxMatchedLength)];
        var prefix = BuildTimePrefixOf(entry.Name);
        var words = VariableName.WordsOf(entry.Name[(prefix?.Length ?? 0)..]);
        var rule = VariableRules.Names.FirstOrDefault(r => r.Name.IsMatch(string.Join('_', words)));
        var usable = IsUsable(value);
        var secret = entry.Generated || rule?.Secret == true || IsSecretName(words, value) || IsSecretValue(value, usable);
        var kind = entry.Generated ? PackageVariableKind.RandomSecret : KindOf(rule, secret, usable);
        var localhost = value != null && VariableRules.Localhost.IsMatch(value);

        return new PackageVariable
        {
            Name = entry.Name,
            Kind = kind,
            Secret = secret,
            BuildTime = prefix != null,
            NamesLocalhost = localhost,
            Value = usable && !secret && kind is not PackageVariableKind.Platform ? value : null,
            Source = new PackageFindingSource { File = file, Line = entry.Line },
            Confidence = ConfidenceOf(rule, kind, value),
            NeedsPerson = !entry.Optional && (kind is PackageVariableKind.Person or PackageVariableKind.Service || (kind == PackageVariableKind.Default && localhost))
        };
    }

    /// <summary>Whether a variable of this name holds a secret, by its name alone. The value only tells <c>TOKEN_TTL=3600</c> from a secret.</summary>
    public static bool NamesSecret(string name, string value)
    {
        var words = VariableName.WordsOf(name[(BuildTimePrefixOf(name)?.Length ?? 0)..]);

        return VariableRules.Names.FirstOrDefault(r => r.Name.IsMatch(string.Join('_', words)))?.Secret == true || IsSecretName(words, value);
    }

    private static string BuildTimePrefixOf(string name) => VariableRules.BuildTimePrefixes.FirstOrDefault(p => name.StartsWith(p, StringComparison.Ordinal) && name.Length > p.Length);

    private static bool IsUsable(string value) => !string.IsNullOrWhiteSpace(value) && IsHarmless(value) && !VariableRules.Placeholder.IsMatch(value);

    private static bool IsHarmless(string value) => VariableRules.Boolean.IsMatch(value) || VariableRules.Number.IsMatch(value) || VariableRules.HarmlessValues.Any(shape => shape.IsMatch(value));

    internal static bool IsSecretName(string[] words, string value)
    {
        var name = string.Join('_', words);

        if (!words.Any(VariableRules.SecretWord.IsMatch) && !VariableRules.SecretLastWord.IsMatch(name)) return false;

        return !VariableRules.PublicKeyName.IsMatch(name) && !IsAboutASecret(words, value);
    }

    // PASSWORD_MIN_LENGTH=8, or a switch such as PASSWORD_LOGIN=true. ADMIN_PIN=4711 is the secret itself.
    private static bool IsAboutASecret(string[] words, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return words.Any(VariableRules.MeasureWord.IsMatch);

        return VariableRules.Boolean.IsMatch(value) || (VariableRules.Number.IsMatch(value) && words.Any(VariableRules.MeasureWord.IsMatch));
    }

    // A value that is neither known to be harmless nor a placeholder may be a real one, whatever the name says.
    private static bool IsSecretValue(string value, bool usable)
    {
        if (string.IsNullOrWhiteSpace(value) || usable) return false;

        return !VariableRules.Placeholder.IsMatch(value) || VariableRules.SecretValue.IsMatch(value);
    }

    private static PackageVariableKind KindOf(VariableNameRule rule, bool secret, bool usable)
    {
        if (rule != null) return rule.Kind;

        return usable && !secret ? PackageVariableKind.Default : PackageVariableKind.Person;
    }

    // An empty example may be one the app can do without, so asking for it is less sure than asking for one with a placeholder.
    private static FindingConfidence ConfidenceOf(VariableNameRule rule, PackageVariableKind kind, string value)
    {
        if (rule != null) return rule.Confidence;

        return kind == PackageVariableKind.Person && string.IsNullOrWhiteSpace(value) ? FindingConfidence.Medium : FindingConfidence.High;
    }
}
