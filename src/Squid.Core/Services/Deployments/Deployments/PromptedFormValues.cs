using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Security;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.Deployments.Deployments;

/// <summary>
/// The values a deployment gives its prompted variables: <c>FormValues</c> as written, and <c>SensitiveFormValues</c>, which a stored deployment
/// holds encrypted (so its JSON, read back by every deployment read, never shows them) and the run decrypts. A name in both takes the sensitive value.
/// </summary>
public static class PromptedFormValues
{
    public const int KdfScope = 0;

    internal static readonly EncryptionContext Context = new(EncryptionPurposes.PromptedForm, KdfScope);

    /// <summary>The values the deployment gives, by variable name, the sensitive ones as they are held (plain before storing, decrypted after).</summary>
    public static Dictionary<string, string> Effective(Dictionary<string, string> formValues, IReadOnlyDictionary<string, string> sensitiveFormValues)
    {
        var effective = new Dictionary<string, string>(formValues ?? []);

        foreach (var (name, value) in sensitiveFormValues ?? new Dictionary<string, string>()) effective[name] = value;

        return effective;
    }

    /// <summary>The stored deployment's values, its sensitive ones decrypted (a legacy plain value passes through).</summary>
    public static Dictionary<string, string> Unprotected(DeploymentRequestPayload payload, IAtRestSecretProtector protector) => Effective(payload?.FormValues, payload?.SensitiveFormValues?.ToDictionary(p => p.Key, p => protector.Unprotect(p.Value, Context)));

    /// <summary>The sensitive values as a stored deployment holds them: encrypted. Null when there are none.</summary>
    public static Dictionary<string, string> Protected(IReadOnlyDictionary<string, string> sensitiveFormValues, IAtRestSecretProtector protector) => sensitiveFormValues is { Count: > 0 } ? sensitiveFormValues.ToDictionary(p => p.Key, p => protector.Protect(p.Value, Context)) : null;

    /// <summary>
    /// What a deployment stores for its prompted values: a plain value given for a prompt declared sensitive (by any of the values of its name that apply to
    /// the deployment, <paramref name="applicable"/>) moves to the sensitive values, which are stored encrypted, so the deployment's JSON never holds it. A name
    /// given in both keeps its sensitive value, as the run takes it. An empty value hides nothing and stays; so does a value for anything that is not a sensitive
    /// prompt. The run reads <see cref="Effective"/> of the two, which is the same before and after. The inputs are not changed.
    /// </summary>
    public static (Dictionary<string, string> FormValues, Dictionary<string, string> SensitiveFormValues) SeparateSensitive(IReadOnlyDictionary<string, string> formValues, IReadOnlyDictionary<string, string> sensitiveFormValues, IEnumerable<VariableDto> applicable)
    {
        var declared = (applicable ?? []).Where(v => v.IsPrompted && v.IsSensitive).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var plain = new Dictionary<string, string>(formValues ?? new Dictionary<string, string>());
        var sensitive = new Dictionary<string, string>(sensitiveFormValues ?? new Dictionary<string, string>());

        foreach (var (name, value) in plain.Where(p => declared.Contains(p.Key) && !string.IsNullOrEmpty(p.Value)).ToList())
        {
            sensitive.TryAdd(name, value);
            plain.Remove(name);
        }

        return (plain, sensitive);
    }

    /// <summary>The variables that can apply to a deployment in <paramref name="deployment"/> (its environment and channel), as the run and the imported-secret check scope them.</summary>
    public static List<VariableDto> ApplyingTo(IEnumerable<VariableDto> variables, VariableScopeContext deployment) => (variables ?? []).Where(v => VariableScopeEvaluator.AppliesAtDeploymentLevel(v, deployment)).ToList();

    /// <summary>
    /// Marks every prompted variable answered from <paramref name="sensitiveFormValues"/> sensitive, so the run masks its value in logs like any
    /// sensitive variable's, even when the variable itself was not declared sensitive.
    /// </summary>
    public static void MarkSensitive(IEnumerable<VariableDto> variables, IReadOnlyDictionary<string, string> sensitiveFormValues)
    {
        if (sensitiveFormValues is not { Count: > 0 }) return;

        foreach (var variable in variables.Where(v => v.IsPrompted && sensitiveFormValues.ContainsKey(v.Name))) variable.IsSensitive = true;
    }

    /// <summary>The prompted variables among <paramref name="variables"/>, one per name in their order, against the values given; null when none prompts.</summary>
    public static List<DeploymentPromptedVariableResult> Describe(IReadOnlyCollection<VariableDto> variables, IReadOnlyDictionary<string, string> formValues)
    {
        var prompted = (variables ?? []).Where(v => v.IsPrompted).GroupBy(v => v.Name, StringComparer.Ordinal).Select(g => DescribeOne(g.ToList(), formValues)).ToList();

        return prompted.Count == 0 ? null : prompted;
    }

    // Several values of one name (scoped values) describe one prompt: the run refuses it when any of them would be missing.
    private static DeploymentPromptedVariableResult DescribeOne(List<VariableDto> values, IReadOnlyDictionary<string, string> formValues) => new()
    {
        Name = values[0].Name,
        Label = values[0].PromptLabel,
        Description = values.Select(v => v.PromptDescription).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)),
        IsRequired = values.Any(v => v.PromptRequired),
        IsSensitive = values.Any(v => v.IsSensitive),
        IsProvided = PromptedVariableMerger.IsProvided(values[0], formValues),
        IsMissing = values.Any(v => PromptedVariableMerger.IsMissing(v, formValues))
    };
}
