using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>A value of the project's environment files that a build by Squid copies into files everybody can read. The value is only for judging and hashing it: it is never stored, shown or logged.</summary>
internal sealed record PublicValue(string Name, string File, int Line, string Value)
{
    public bool LooksPrivate { get; init; }

    /// <summary>Without the value, wherever it is written.</summary>
    public override string ToString() => $"{Name} ({File}:{Line})";
}

/// <summary>
/// Finds the lines of an environment file that reach a build, exactly those the build script keeps (<c>public_lines</c> in BuildImage.sh), and says which hold something that does not belong there.
/// It judges each line by itself, as the script does: a key over several lines is told by its first one.
/// </summary>
internal static class PublicValues
{
    /// <summary>The environment files of which a build gets the public lines. The script names the same ones.</summary>
    public static readonly string[] Files = [".env", ".env.local", ".env.production", ".env.production.local"];

    // The part of a JSON web token that says what it may do.
    private const string RoleClaim = "role";
    private const string PublicRole = "anon";

    private static readonly char[] LineEnds = ['\n', '\r', '\0'];

    private static readonly Regex Line = new($@"^[ \t\v\f]*(?:export[ \t\v\f]+)?(?<name>(?:{string.Join('|', VariableRules.BuildTimePrefixes)})[A-Za-z0-9_]+)[ \t\v\f]*=(?<value>.*)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<PublicValue> Read(string file, string text)
    {
        var found = new List<PublicValue>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split(LineEnds);

        for (var i = 0; i < lines.Length; i++)
        {
            var match = Line.Match(lines[i]);

            if (!match.Success) continue;

            var (name, value) = (match.Groups["name"].Value, match.Groups["value"].Value.Trim());

            found.Add(new PublicValue(name, file, i + 1, value) { LooksPrivate = LooksPrivate(name, value.Trim('"', '\'', '`', ' ')) });
        }

        return found;
    }

    private static bool LooksPrivate(string name, string value)
    {
        if (value.Length == 0) return false;

        if (RoleOf(value) is { } role) return role != PublicRole;

        var words = VariableName.WordsOf(name[VariableRules.BuildTimePrefixes.First(p => name.StartsWith(p, StringComparison.Ordinal)).Length..]);

        if (IsMeantForBrowsers(words)) return VariableRules.NeverForBrowsers.IsMatch(value);

        return VariableRules.SecretValue.IsMatch(value) || VariableRules.NeverForBrowsers.IsMatch(value) || (VariableClassifier.IsSecretName(words, value) && !VariableRules.Placeholder.IsMatch(value));
    }

    private static bool IsMeantForBrowsers(IReadOnlyList<string> words) => VariableRules.MeantForBrowsers.IsMatch(string.Join('_', words)) && !words.Any(VariableRules.ForServersWord.IsMatch);

    // Null when it is no such token. One that does not say its role is taken for a private one: "" is not the public role.
    private static string RoleOf(string value)
    {
        var parts = value.Split('.');

        if (parts.Length != 3 || !parts[0].StartsWith("eyJ", StringComparison.Ordinal)) return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            using var claims = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '='))));

            return claims.RootElement.TryGetProperty(RoleClaim, out var role) && role.ValueKind == JsonValueKind.String ? role.GetString() : string.Empty;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return string.Empty;
        }
    }
}
