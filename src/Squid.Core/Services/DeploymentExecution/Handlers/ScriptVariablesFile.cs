using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// The variables a script asked for by prefix, as a private file beside it, so a sensitive value is never part of the script's text, its arguments or its environment.
/// One line for each variable, ordered by name: the name without the prefix, a space, and the value in Base64 (UTF-8), so a value can hold anything.
/// </summary>
public static class ScriptVariablesFile
{
    /// <summary>The file's name in the script's working folder. Scripts read it by this name, so it cannot change.</summary>
    public const string FileName = "squid-variables.txt";

    private static readonly Regex UsableName = new(@"^[^\s=#\p{C}][^\s=\p{C}]*\z", RegexOptions.CultureInvariant);

    public static bool IsUsableName(string name) => UsableName.IsMatch(name);

    public static DeploymentFile Build(string prefix, List<VariableDto> variables)
    {
        var values = VariableDictionaryFactory.Create(variables);
        var lines = NamesOf(prefix, variables).Select(name => $"{name} {Encode(values.Get(prefix + name))}\n");

        return DeploymentFile.Asset(FileName, Encoding.UTF8.GetBytes(string.Concat(lines))) with { IsPrivate = true };
    }

    /// <summary>Variable names ignore case, so two that differ only in case are one variable; the last one given is its value and its spelling.</summary>
    private static IEnumerable<string> NamesOf(string prefix, List<VariableDto> variables)
    {
        return (variables ?? [])
            .Where(v => v?.Name != null && v.Name.Length > prefix.Length && v.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(v => v.Name[prefix.Length..], StringComparer.OrdinalIgnoreCase)
            .Select(same => Checked(same.Last().Name[prefix.Length..]))
            .Order(StringComparer.Ordinal);
    }

    private static string Checked(string name)
    {
        if (IsUsableName(name)) return name;

        throw new DeploymentValidationException($"The variable name '{name}' cannot be sent to the script: a name has no spaces and no '=', and does not start with '#'. Rename the variable.");
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));
}
