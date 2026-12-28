using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>A variable's name as its words, whatever style it is written in: <c>Google__ClientSecret</c>, <c>google.client-secret</c> and <c>GOOGLE_CLIENT_SECRET</c> are the same three.</summary>
internal static class VariableName
{
    private static readonly Regex WordPattern = new("[A-Z0-9]+(?![a-z])|[A-Z]?[a-z0-9]+", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static string[] WordsOf(string name) => WordPattern.Matches(name).Select(m => m.Value.ToUpperInvariant()).ToArray();
}
