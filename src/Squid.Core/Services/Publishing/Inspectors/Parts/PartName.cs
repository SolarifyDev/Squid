using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>Names of parts, short and plain enough to be part of the name of a container.</summary>
internal static class PartName
{
    /// <summary>The part whose file has no name of its own.</summary>
    public const string Main = "app";

    private static readonly Regex Valid = StackRules.Pattern($@"^[a-z](?:[a-z0-9-]{{0,{PackagePart.MaxNameLength - 2}}}[a-z0-9])?\z");

    // Room for the number that tells two of the same name apart.
    private const int MaxMadeLength = PackagePart.MaxNameLength - 3;

    public static bool IsValid(string name) => Valid.IsMatch(name);

    /// <summary>The words of a name as a part's name: <c>SmartAssistant</c> and <c>smart_assistant</c> are both <c>smart-assistant</c>.</summary>
    public static string From(IReadOnlyList<string> words)
    {
        var name = string.Join('-', words).ToLowerInvariant();

        if (name.Length == 0) return Main;

        if (!char.IsAsciiLetter(name[0])) name = $"{Main}-{name}";

        return name.Length <= MaxMadeLength ? name : name[..MaxMadeLength].TrimEnd('-');
    }

    public static string From(string name) => From(VariableName.WordsOf(name));

    /// <summary>Gives the second part of a name a number.</summary>
    public static void MakeUnique(IEnumerable<PackagePart> parts)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var part in parts)
        {
            var name = part.Name;

            for (var number = 2; !taken.Add(part.Name); number++) part.Name = $"{name}-{number}";
        }
    }
}
