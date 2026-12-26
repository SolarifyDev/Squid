using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Filtering;

/// <summary>
/// Single source of truth for "which targets does a step run on?" — the
/// step-role → machine match used by BOTH the planner (preview) and the
/// executor's runtime target resolution. Having one implementation guarantees
/// the machines a preview reports as matched are EXACTLY the machines the
/// deployment actually runs on; there is no second, drift-prone matcher.
///
/// <para><b>Rules</b>: a step's required roles come from its
/// <see cref="SpecialVariables.Step.TargetRoles"/> property (comma-separated).
/// An absent / blank / whitespace-only value means the step is unscoped and
/// matches every candidate target. Otherwise a target matches when its roles
/// overlap the required roles (case-insensitive).</para>
/// </summary>
public static class StepRoleMatcher
{
    internal const string LegacyTargetRolesPropertyName = "TargetRoles";

    /// <summary>
    /// The roles a step requires of a target, ordered + case-insensitive.
    /// Empty means "unscoped — matches all targets".
    /// </summary>
    public static IReadOnlyList<string> RequiredRoles(DeploymentStepDto step)
    {
        var rawValue = step?.Properties?.FirstOrDefault(p => p.PropertyName == SpecialVariables.Step.TargetRoles)?.PropertyValue;

        if (string.IsNullOrWhiteSpace(rawValue))
            return Array.Empty<string>();

        return DeploymentTargetFinder.ParseCsvRoles(rawValue)
            .OrderBy(role => role, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static HashSet<string> RequiredRolesSet(IReadOnlyDictionary<string, string> properties)
    {
        if (properties == null)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawValue = properties.GetValueOrDefault(SpecialVariables.Step.TargetRoles);
        if (string.IsNullOrWhiteSpace(rawValue))
            rawValue = properties.GetValueOrDefault(LegacyTargetRolesPropertyName);

        return string.IsNullOrWhiteSpace(rawValue)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : DeploymentTargetFinder.ParseCsvRoles(rawValue);
    }

    // Legacy Runbook snapshots can use the short key. Normalize the execution
    // copy only, leaving ordinary deployments and the published snapshot alone.
    internal static void NormalizeRunbookRoles(DeploymentStepDto step)
    {
        var legacy = step.Properties?.FirstOrDefault(p => p.PropertyName == LegacyTargetRolesPropertyName);
        if (string.IsNullOrWhiteSpace(legacy?.PropertyValue)) return;
        var primary = step.Properties.FirstOrDefault(p => p.PropertyName == SpecialVariables.Step.TargetRoles);
        if (primary == null)
            step.Properties.Add(new DeploymentStepPropertyDto { StepId = step.Id, PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = legacy.PropertyValue });
        else if (string.IsNullOrWhiteSpace(primary.PropertyValue))
            primary.PropertyValue = legacy.PropertyValue;
    }

    internal static bool MatchesAction(DeploymentActionDto action, CommunicationStyle style, IEnumerable<string> machineRoles)
        => style == CommunicationStyle.None || action.MachineRoles is not { Count: > 0 } || Matches(action.MachineRoles, machineRoles);

    /// <summary>
    /// Whether a target whose roles are <paramref name="machineRoles"/> matches a
    /// step requiring <paramref name="requiredRoles"/>. Empty required roles match
    /// everything; otherwise the sets must overlap (case-insensitive).
    /// </summary>
    public static bool Matches(IReadOnlyCollection<string> requiredRoles, IEnumerable<string> machineRoles)
    {
        if (requiredRoles.Count == 0) return true;

        var roleSet = new HashSet<string>(requiredRoles, StringComparer.OrdinalIgnoreCase);

        return machineRoles.Any(roleSet.Contains);
    }
}
