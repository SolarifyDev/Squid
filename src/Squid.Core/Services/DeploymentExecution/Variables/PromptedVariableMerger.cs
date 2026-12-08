using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Variables;

public static class PromptedVariableMerger
{
    public static void MergePromptedValues(List<VariableDto> variables, Dictionary<string, string> formValues)
    {
        if (formValues == null || formValues.Count == 0) return;

        foreach (var variable in variables)
        {
            if (!variable.IsPrompted) continue;

            if (formValues.TryGetValue(variable.Name, out var overrideValue))
                variable.Value = overrideValue;
        }
    }

    public static List<string> ValidateRequiredPrompts(List<VariableDto> variables, Dictionary<string, string> formValues) => variables.Where(v => IsMissing(v, formValues)).Select(v => $"Required prompted variable \"{v.PromptLabel}\" ({v.Name}) has no value provided.").ToList();

    /// <summary>The one rule the run refuses a deployment by and a preview reports: a required prompt with no value given and no default.</summary>
    public static bool IsMissing(VariableDto variable, IReadOnlyDictionary<string, string> formValues) => variable.IsPrompted && variable.PromptRequired && !IsProvided(variable, formValues) && string.IsNullOrEmpty(variable.Value);

    public static bool IsProvided(VariableDto variable, IReadOnlyDictionary<string, string> formValues) => formValues != null && formValues.TryGetValue(variable.Name, out var value) && !string.IsNullOrEmpty(value);
}
