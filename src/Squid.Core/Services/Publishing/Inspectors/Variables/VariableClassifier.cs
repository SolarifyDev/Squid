using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>Says of one variable of an example file who can give it a value, and keeps the example's value only when it is a default worth using.</summary>
internal static class VariableClassifier
{
    // Enough of a value to tell what it is, as a longer one is never kept. Searching a value of a million characters would take the patterns longer than they are given.
    private const int MaxMatchedLength = PackageInspectionContext.MaxValueLength + 1;

    public static PackageVariable Classify(EnvExampleEntry entry, string file)
    {
        var value = entry.Value?[..Math.Min(entry.Value.Length, MaxMatchedLength)];
        var prefix = VariableRules.BuildTimePrefixes.FirstOrDefault(p => entry.Name.StartsWith(p, StringComparison.Ordinal) && entry.Name.Length > p.Length);
        var name = entry.Name[(prefix?.Length ?? 0)..];
        var rule = VariableRules.Names.FirstOrDefault(r => r.Name.IsMatch(name));
        var usable = IsUsable(value);
        var secret = IsSecret(name, value, rule);
        var kind = KindOf(rule, secret, usable);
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
            NeedsPerson = kind is PackageVariableKind.Person or PackageVariableKind.Service || (kind == PackageVariableKind.Default && localhost)
        };
    }

    private static bool IsUsable(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= PackageInspectionContext.MaxValueLength && !value.Any(char.IsControl) && !VariableRules.Placeholder.IsMatch(value) && !VariableRules.Expression.IsMatch(value);

    private static bool IsSecret(string name, string value, VariableNameRule rule)
    {
        if (rule?.Secret == true || (value != null && VariableRules.SecretValue.IsMatch(value))) return true;

        return VariableRules.SecretName.IsMatch(name) && !VariableRules.PublicKeyName.IsMatch(name);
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
