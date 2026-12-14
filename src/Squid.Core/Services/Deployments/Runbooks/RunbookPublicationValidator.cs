using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.Deployments.Runbooks;

internal static class RunbookPublicationValidator
{
    private static readonly HashSet<string> UnsupportedActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        SpecialVariables.ActionTypes.Manual,
        SpecialVariables.ActionTypeAliases.ManualIntervention,
        SpecialVariables.ActionTypes.HealthCheck
    };

    private static readonly HashSet<string> PackageRequiringActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        SpecialVariables.ActionTypes.TentaclePackage,
        SpecialVariables.ActionTypes.DeployToIISWebSite,
        SpecialVariables.ActionTypeAliases.IIS,
        SpecialVariables.ActionTypes.DeployWindowsService,
        SpecialVariables.ActionTypeAliases.WindowsService,
        SpecialVariables.ActionTypes.HelmChartUpgrade
    };

    public static void EnsureSupported(
        DeploymentProcessSnapshotDataDto draft,
        IActionHandlerRegistry actionHandlerRegistry = null)
    {
        if (draft?.StepSnapshots == null)
            throw Invalid("Runbook process snapshot is missing.");

        var steps = draft.StepSnapshots.Where(s => !s.IsDisabled).ToList();
        if (steps.Count == 0 || steps.All(s => s.ActionSnapshots.All(a => a.IsDisabled)))
            throw Invalid("Add at least one enabled step with an enabled action before publishing.");

        foreach (var step in steps)
        {
            foreach (var action in step.ActionSnapshots.Where(a => !a.IsDisabled))
            {
                if (string.IsNullOrWhiteSpace(action.ActionType))
                    throw Invalid($"Action '{action.Name}' must specify an action type.");

                if (UnsupportedActionTypes.Contains(action.ActionType))
                    throw Invalid($"Action '{action.Name}' uses action type '{action.ActionType}', which is not supported in Runbooks.");

                if (PackageRequiringActionTypes.Contains(action.ActionType))
                    throw Invalid($"Action '{action.Name}' uses package-backed action type '{action.ActionType}', which is not supported in Runbooks.");

                if (actionHandlerRegistry != null && actionHandlerRegistry.Resolve(ToActionDto(step.Id, action)) == null)
                    throw Invalid($"Action '{action.Name}' uses unsupported action type '{action.ActionType}'.");

                if (action.Channels is { Count: > 0 } || action.CanBeUsedForProjectVersioning)
                    throw Invalid($"Action '{action.Name}' uses release-only settings that do not apply to Runbooks.");

                if (HasPackageBacking(action))
                    throw Invalid($"Action '{action.Name}' references a package, which is not supported in Runbooks.");

                var executionLocation = action.Properties?.GetValueOrDefault(SpecialVariables.Action.ScriptExecutionLocation);
                if (string.Equals(executionLocation, "WorkerPool", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(executionLocation, "WorkerPoolForRoles", StringComparison.OrdinalIgnoreCase))
                {
                    throw Invalid($"Action '{action.Name}' uses unsupported execution location '{executionLocation}'.");
                }

                if (string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase))
                {
                    var scriptSource = action.Properties?.GetValueOrDefault(SpecialVariables.Action.ScriptSource);
                    if (string.Equals(scriptSource, "GitRepository", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(scriptSource, "Package", StringComparison.OrdinalIgnoreCase))
                    {
                        throw Invalid($"Action '{action.Name}' uses unsupported script source '{scriptSource}'.");
                    }

                    if ((string.IsNullOrEmpty(scriptSource) || string.Equals(scriptSource, "Inline", StringComparison.OrdinalIgnoreCase))
                        && string.IsNullOrWhiteSpace(action.Properties?.GetValueOrDefault(SpecialVariables.Action.ScriptBody)))
                    {
                        throw Invalid($"Action '{action.Name}' must have a non-empty inline script body.");
                    }
                }
            }
        }
    }

    private static bool HasPackageBacking(DeploymentActionSnapshotDataDto action)
    {
        var properties = action.Properties;
        if (properties == null || properties.Count == 0)
            return false;

        if (!string.IsNullOrWhiteSpace(properties.GetValueOrDefault(SpecialVariables.Action.PackageId))
            || !string.IsNullOrWhiteSpace(properties.GetValueOrDefault(SpecialVariables.Action.PackageFeedId)))
        {
            return true;
        }

        if (string.Equals(properties.GetValueOrDefault(SpecialVariables.Action.ScriptSource), "Package", StringComparison.OrdinalIgnoreCase))
            return true;

        var containersJson = properties.GetValueOrDefault(KubernetesProperties.Containers);
        if (!string.IsNullOrWhiteSpace(containersJson) && HasContainerPackageReference(containersJson))
            return true;

        return false;
    }

    private static bool HasContainerPackageReference(string containersJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(containersJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                if (item.TryGetProperty(KubernetesContainerPayloadProperties.PackageId, out var pkg)
                    && pkg.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(pkg.GetString()))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Malformed container JSON is handled by the action property schema validator.
        }

        return false;
    }

    internal static DeploymentActionDto ToActionDto(int stepId, DeploymentActionSnapshotDataDto action) => new()
    {
        Id = action.Id,
        StepId = stepId,
        ActionOrder = action.ActionOrder,
        Name = action.Name,
        ActionType = action.ActionType,
        WorkerPoolId = action.WorkerPoolId,
        IsDisabled = action.IsDisabled,
        IsRequired = action.IsRequired,
        CanBeUsedForProjectVersioning = action.CanBeUsedForProjectVersioning,
        Properties = action.Properties?.Select(kvp => new DeploymentActionPropertyDto
        {
            ActionId = action.Id,
            PropertyName = kvp.Key,
            PropertyValue = kvp.Value
        }).ToList() ?? []
    };

    private static RunbookValidationException Invalid(string message) =>
        new("runbook.unsupported_draft", "ProcessId", message);
}
