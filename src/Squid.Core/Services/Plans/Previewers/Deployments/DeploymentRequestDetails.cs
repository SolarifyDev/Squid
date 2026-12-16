using System.Globalization;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.Core.Services.Plans.Previewers.Deployments;

/// <summary>
/// The lines of a deployment's details that come from the request itself rather than from the release and environment: every input of
/// <see cref="CreateDeploymentCommand"/> that changes what runs (the prompted values, the machines chosen or left out, the actions skipped, the flags,
/// the times, the name and comments). One line for each that is not at its default, in the order a person should weigh them; every caller-supplied text
/// is cleaned and cut like the rest, and a cut value says how long it really is. A sensitive value is only ever said to be set, by name.
/// </summary>
public static class DeploymentRequestDetails
{
    public static IEnumerable<string> Of(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        return PromptedValueLines(command, result)
            .Concat(MachineLines(command, result))
            .Concat(SkipLines(command, result))
            .Concat(FlagLines(command))
            .Concat(TimeLines(command))
            .Concat(LabelLines(command));
    }

    // ── Prompted values ─────────────────────────────────────────────────────

    private static IEnumerable<string> PromptedValueLines(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        var plain = command.FormValues ?? [];
        var sensitive = command.SensitiveFormValues ?? [];
        var declared = (result.PromptedVariables ?? []).Where(p => p.IsSensitive).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var name in plain.Keys.Concat(sensitive.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var line = PromptedValueLine(name, plain.GetValueOrDefault(name), sensitive.TryGetValue(name, out var given), given, declared.Contains(name));

            if (line != null) yield return line;
        }
    }

    // A name in the sensitive values shadows the plain one (the run takes the sensitive value), so the plain one is never shown; a plain value for a
    // prompt declared sensitive is a sensitive value too, however it was sent.
    private static string PromptedValueLine(string name, string plainValue, bool inSensitive, string sensitiveValue, bool declaredSensitive)
    {
        if (inSensitive) return string.IsNullOrEmpty(sensitiveValue) ? null : SensitiveLine(name);

        if (declaredSensitive) return string.IsNullOrEmpty(plainValue) ? null : SensitiveLine(name);

        return $"Prompted value \"{V(name)}\" = {QuotedLong(plainValue, "value")}";
    }

    private static string SensitiveLine(string name) => $"Sensitive prompted value \"{V(name)}\" is set (value not shown)";

    // ── Machines ────────────────────────────────────────────────────────────

    private static IEnumerable<string> MachineLines(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        var specific = MachinesLine("Only on these machines", command.SpecificMachineIds, result.SpecificMachines);
        var excluded = MachinesLine("Leaves out these machines", command.ExcludedMachineIds, result.ExcludedMachines);

        return new[] { specific, excluded }.Where(line => line != null);
    }

    private static string MachinesLine(string title, IEnumerable<string> requested, IReadOnlyCollection<DeploymentPreviewTargetResult> known)
    {
        var ids = PositiveIds(requested);

        if (ids.Count == 0) return null;

        return $"{title}: {string.Join(", ", ids.Select(id => MachineText(id, known)))}";
    }

    private static string MachineText(int id, IReadOnlyCollection<DeploymentPreviewTargetResult> known) => known?.FirstOrDefault(m => m.MachineId == id) is { MachineName: { } name } ? $"\"{V(name)}\"" : $"#{id} (not in this environment)";

    private static List<int> PositiveIds(IEnumerable<string> raw) => (raw ?? []).Select(id => int.TryParse(id?.Trim(), out var parsed) ? parsed : 0).Where(id => id > 0).Distinct().Order().ToList();

    // ── Skipped steps and actions ───────────────────────────────────────────

    private static IEnumerable<string> SkipLines(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        var steps = result.Steps.Where(step => step.IsSkippedByRequest).Select(step => $"\"{V(step.StepName)}\"").ToList();
        var actions = SkippedActionsLine(command, result);

        if (steps.Count > 0) yield return $"Steps skipped at the caller's request (all their actions): {string.Join(", ", steps)}";

        if (actions != null) yield return actions;
    }

    private static string SkippedActionsLine(CreateDeploymentCommand command, DeploymentPreviewResult result)
    {
        var ids = (command.SkipActionIds ?? []).Where(id => id > 0).Distinct().Order().ToList();

        if (ids.Count == 0) return null;

        return $"Actions skipped at the caller's request: {string.Join(", ", ids.Select(id => SkippedActionText(id, result)))}";
    }

    private static string SkippedActionText(int id, DeploymentPreviewResult result)
    {
        var found = result.Steps.SelectMany(step => (step.SkippedActions ?? []).Select(action => (Step: step, Action: action))).FirstOrDefault(pair => pair.Action.ActionId == id);

        if (found.Action != null) return $"\"{V(found.Action.ActionName)}\" (step \"{V(found.Step.StepName)}\")";

        return result.Steps.Count == 0 ? $"#{id}" : $"#{id} (no action with this id in the release)";
    }

    // ── Flags, times, name and comments ─────────────────────────────────────

    private static IEnumerable<string> FlagLines(CreateDeploymentCommand command)
    {
        if (command.UseGuidedFailure) yield return "Pauses for guided failure handling when a step fails";

        if (command.ForcePackageDownload) yield return "Downloads every package again, even those already on the server";

        if (command.ForcePackageRedeployment) yield return "Redeploys packages even when the same version is already deployed";
    }

    private static IEnumerable<string> TimeLines(CreateDeploymentCommand command)
    {
        if (command.QueueTime is { } start) yield return $"Starts at {Utc(start)} instead of at once";

        if (command.QueueTimeExpiry is { } expiry) yield return $"Is dropped if it has not started by {Utc(expiry)}";
    }

    private static string Utc(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static IEnumerable<string> LabelLines(CreateDeploymentCommand command)
    {
        if (!string.IsNullOrWhiteSpace(command.Name)) yield return $"Named {Quoted(command.Name, "text")}";

        if (!string.IsNullOrWhiteSpace(command.Comments)) yield return $"Comments: {QuotedLong(command.Comments, "text")}";
    }

    // ── Text ────────────────────────────────────────────────────────────────

    private static string V(string value) => PersonText.Value(value);

    /// <summary>A name or label in quotes, cleaned and cut at what a person reads as a name; the line says how long the whole is when it was cut.</summary>
    private static string Quoted(string text, string noun)
    {
        var quoted = $"\"{V(text)}\"";

        return PersonText.Clean(text, int.MaxValue).Length > PersonText.MaxValueLength ? $"{quoted} (cut: the full {noun} is {text.Length} characters)" : quoted;
    }

    /// <summary>
    /// A value a person approves, in quotes, cleaned and whole up to <see cref="PersonText.MaxLongValueLength"/>: a payload hidden after a short cut would be approved unseen.
    /// Beyond it the line says it was cut, how long the whole is, and that the rest was not shown.
    /// </summary>
    private static string QuotedLong(string text, string noun)
    {
        var quoted = $"\"{PersonText.LongValue(text)}\"";

        return PersonText.Clean(text, int.MaxValue).Length > PersonText.MaxLongValueLength ? $"{quoted} (cut: the full {noun} is {text.Length} characters; the rest is not shown)" : quoted;
    }
}
