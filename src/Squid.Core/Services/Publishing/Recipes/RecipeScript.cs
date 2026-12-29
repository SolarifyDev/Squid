using System.Text;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// A recipe's bash script: the shared prelude, its own template, the parts it asks for and the shared container template, with every <c>{{Name}}</c> replaced by its value in one pass. One
/// pass, so a value that itself contains <c>{{Other}}</c> is never substituted again; a name with no value is an error, so a typo in a template cannot ship.
/// </summary>
public static class RecipeScript
{
    private const string ResourcePrefix = "Squid.Core.Resources.Recipes.";
    private const string PreludeTemplate = "Prelude";
    private const string ContainerAppTemplate = "ContainerApp";
    private const string RunOneTemplate = "ContainerAppRun";
    private const string RunPartsTemplate = "ContainerParts";
    private const string RunKeepingTemplate = "ContainerAppRunKeeping";

    private static readonly Regex Placeholder = new(@"\{\{(\w+)\}\}", RegexOptions.Compiled);

    public static string Render(string recipeTemplate, IReadOnlyDictionary<string, string> values, params string[] parts) => Render(recipeTemplate, RunOneTemplate, values, parts);

    /// <summary>The script for an app of several parts: it replaces them all, or none.</summary>
    public static string RenderParts(string recipeTemplate, IReadOnlyDictionary<string, string> values, params string[] parts) => Render(recipeTemplate, RunPartsTemplate, values, parts);

    /// <summary>The script for an app of one part that keeps a folder.</summary>
    public static string RenderKeeping(string recipeTemplate, IReadOnlyDictionary<string, string> values, params string[] parts) => Render(recipeTemplate, RunKeepingTemplate, values, parts);

    /// <summary>A script that is no deployment: it does one thing on a server when a person asks for it. The parts come before the template.</summary>
    public static string RenderAlone(string template, IReadOnlyDictionary<string, string> values, params string[] parts) => Fill(Load(PreludeTemplate) + string.Concat(parts.Select(Load)) + Load(template), values);

    private static string Render(string recipeTemplate, string runTemplate, IReadOnlyDictionary<string, string> values, string[] parts)
    {
        var template = Load(PreludeTemplate) + Load(recipeTemplate) + string.Concat(parts.Select(Load)) + Load(ContainerAppTemplate) + Load(runTemplate);

        return Fill(template, values);
    }

    private static string Fill(string template, IReadOnlyDictionary<string, string> values) => Placeholder.Replace(template, match => ValueOf(match.Groups[1].Value, values));

    private static string ValueOf(string name, IReadOnlyDictionary<string, string> values)
    {
        return values.TryGetValue(name, out var value) ? value : throw new InvalidOperationException($"The script template uses '{{{{{name}}}}}' but no value was given for it.");
    }

    private static string Load(string template)
    {
        var assembly = typeof(RecipeScript).Assembly;
        var name = $"{ResourcePrefix}{template}.sh";

        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Embedded resource '{name}' not found in assembly '{assembly.GetName().Name}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        return reader.ReadToEnd();
    }
}
